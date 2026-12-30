using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Aggregating;

/// <summary>What an aggregation computes: its aggregates, one of each (<see cref="AggregateIdentity"/>), and the columns of its group key.</summary>
internal sealed class AggregationPlan
{
    internal AggregationPlan(ReadOnlySpan<SymNode> results, ColumnShape[] keys)
    {
        Keys = keys;
        List<IAggregateNode> aggregates = [];
        List<IChosenColumn> chosen = [];
        foreach (SymNode node in results)
        {
            switch (node)
            {
                case IAggregateNode { Filter: { } filter } when ReferenceEquals(filter, RowFilter.Ending):
                    throw new InvalidOperationException(
                        $"'{node}' reads the rows whose lists end at a prefix, which only a group by prefixes has: GroupByPrefixes(…).Select(g => g.Ending.Count()).");
                case IAggregateNode aggregate:
                    Add(aggregates, aggregate);
                    break;
                case IKeyNode when keys.Length > 0:
                    break;
                case IKeyNode:
                    throw new InvalidOperationException("A group key is a result of a grouped scan only.");
                case IChosenColumn column:
                    // The row is an aggregate, its position; the column is read from it after the pass.
                    Add(aggregates, column.Row);
                    if (!chosen.Exists(known => string.Equals(known.Key, column.Key, StringComparison.Ordinal)))
                    {
                        chosen.Add(column);
                    }

                    break;
                default:
                    throw new InvalidOperationException($"'{node}' is not an aggregate: a result is an aggregate of the lambda's argument, or the group's key.");
            }
        }

        // A mean of a group by reads the slot of the sum of its column and its rows, when the
        // selection holds one: the sum's states keep the total and the count both need.
        List<(AggregateIdentity Mean, IAggregateNode Sum)> shares = [];
        if (keys.Length > 0)
        {
            for (int i = aggregates.Count - 1; i >= 0; i--)
            {
                IAggregateNode mean = aggregates[i];
                if (mean.Kind != AggregateKind.Average || mean.Input is not { Kind: StorageKind.Primitive } input)
                {
                    continue;
                }

                IAggregateNode? sum = aggregates.Find(known =>
                    known.Kind == AggregateKind.Sum && known.Input is { } summed && summed.Is(input)
                    && string.Equals(known.Filter?.Key, mean.Filter?.Key, StringComparison.Ordinal));
                if (sum is not null)
                {
                    shares.Add((mean.Identity, sum));
                    aggregates.RemoveAt(i);
                }
            }
        }

        Aggregates = [.. aggregates];
        Shares = new (AggregateIdentity, int)[shares.Count];
        MeanRead = new bool[Aggregates.Length];
        for (int s = 0; s < shares.Count; s++)
        {
            Shares[s] = (shares[s].Mean, IndexOf(shares[s].Sum));
            MeanRead[Shares[s].Sum] = true;
        }

        Chosen = [.. chosen];
        ChosenRows = Rows(Chosen);
        Filters = new FilterPlan(Aggregates);
        Ordered = Array.Exists(Aggregates, static a => a.Kind == AggregateKind.Increase);
        TakesOrders = Array.Exists(Aggregates, static a => a.Order is not null);
    }

    /// <summary>Whether an aggregate reads its points in the order of a column, a growth or a first or last point: its batches carry that column.</summary>
    internal bool TakesOrders { get; }

    /// <summary>
    /// Whether an aggregate takes its points in the order of a column and keeps runs of them, a growth's
    /// (<see cref="AggregateKind.Increase"/>): the pass then numbers its rows, a run keeping where it lies, and the groups
    /// whose runs cross are settled after it by a read of their rows alone (<see cref="GrowthReads"/>).
    /// </summary>
    internal bool Ordered { get; }

    /// <summary>The means that read the slot of a sum, and that slot.</summary>
    internal (AggregateIdentity Mean, int Sum)[] Shares { get; }

    /// <summary>
    /// Whether a mean reads the slot of each aggregate (<see cref="Shares"/>): a sum that none reads
    /// keeps its total alone, without the count a mean divides by.
    /// </summary>
    internal bool[] MeanRead { get; }

    /// <summary>The columns read from chosen rows, each once: fetched after the pass by the rows' positions.</summary>
    internal IChosenColumn[] Chosen { get; }

    /// <summary>The chosen rows, each once, and the columns of <see cref="Chosen"/> read from each.</summary>
    internal (IAggregateNode Row, int[] Columns)[] ChosenRows { get; }

    internal IAggregateNode[] Aggregates { get; }

    /// <summary>The filters of the aggregates of filtered groups, and the predicates they read.</summary>
    internal FilterPlan Filters { get; }

    internal ColumnShape[] Keys { get; }

    internal bool Grouped => Keys.Length > 0;

    /// <summary>
    /// Whether a key that streams is grouped as one that does not all the same: the switch the
    /// bench and the tests compare the two paths with. Every query made from the plan sees it.
    /// </summary>
    internal bool Blocking { get; set; }

    /// <summary>
    /// Whether the groups wait for the end of the pass whatever their key: asked (<see cref="Blocking"/>), or held by an
    /// aggregate over an order, whose groups are settled once every run of their points is known (<see cref="Ordered"/>).
    /// </summary>
    internal bool HoldsGroups => Blocking || Ordered;

    /// <summary>
    /// Whether a key its zones may prove final streams on several lanes all the same, where its pass blocks
    /// by default there (<see cref="ZoneFinality.Candidate"/>): the switch the bench and the tests compare
    /// the two paths with.
    /// </summary>
    internal bool ZonesAtEveryDegree { get; set; }

    /// <summary>What the plan's last run did, lane by lane, and its merge; null before one.</summary>
    internal AggregationRun? LastRun { get; set; }

    /// <summary>The groups the plan's last run found, before any operator on them.</summary>
    internal long LastGroups { get; set; }

    /// <summary>The groups whose runs of points crossed in the plan's last run, their rows read again (<see cref="GrowthReads"/>).</summary>
    internal long LastGroupsReadAgain => Atomic.Read(ref _groupsReadAgain);

    /// <summary>The rows those groups' runs lay between, read again.</summary>
    internal long LastRowsReadAgain => Atomic.Read(ref _rowsReadAgain);

    /// <summary>The time those reads took, in <see cref="Stopwatch"/> ticks.</summary>
    internal long LastReadAgainTicks => Atomic.Read(ref _readAgainTicks);

    /// <summary>The time the settling of the growths took, the folds of every group's runs and the reads again, in <see cref="Stopwatch"/> ticks.</summary>
    internal long LastSettleTicks => Atomic.Read(ref _settleTicks);

    private long _groupsReadAgain;
    private long _rowsReadAgain;
    private long _readAgainTicks;
    private long _settleTicks;

    /// <summary>Counts what a settling read again, which the next run starts from nothing.</summary>
    internal void ReadAgain(long groups, long rows, long ticks = 0)
    {
        Atomic.Add(ref _groupsReadAgain, groups);
        Atomic.Add(ref _rowsReadAgain, rows);
        Atomic.Add(ref _readAgainTicks, ticks);
    }

    /// <summary>Counts the time a settling took.</summary>
    internal void Settled(long ticks) => Atomic.Add(ref _settleTicks, ticks);

    /// <summary>Forgets what the last run read again.</summary>
    internal void ReadNothingAgain()
    {
        Atomic.Exchange(ref _groupsReadAgain, 0);
        Atomic.Exchange(ref _rowsReadAgain, 0);
        Atomic.Exchange(ref _readAgainTicks, 0);
        Atomic.Exchange(ref _settleTicks, 0);
    }

    /// <summary>The most bytes the plan's last run held of its memory budget at once.</summary>
    internal long LastPeakBytes { get; set; }

    /// <summary>The key blocks the plan's last run grouped, by how.</summary>
    internal (long ByRange, long ByCode, long Hashed) LastKeyBlocks { get; set; }

    /// <summary>The time from the first move of the plan's last result to its first batch, in <see cref="Stopwatch"/> ticks.</summary>
    internal long LastFirstBatchTicks { get; set; }

    /// <summary>The chunks the last run's top-k ranked on tasks of their own; one when it ranked its groups at once.</summary>
    internal int LastTopChunks { get; set; }

    /// <summary>The groups the parts of the last run's spilled result gave to the sort of its order; zero when it sorted none in runs.</summary>
    internal long LastSortedGroups { get; set; }

    /// <summary>What the plan's last run did, as the query's metrics say it (docs/design/16-queries.md §10); null before one.</summary>
    internal GroupMetrics? Metrics()
    {
        if (LastRun is not { } run)
        {
            return null;
        }

        CoreRun? core = run.Core;
        return new GroupMetrics(
            LastGroups,
            PeakGroups,
            LastPeakBytes,
            run.Lanes.Length,
            run.MergeParts,
            core is not null,
            core?.Flushes ?? 0,
            core?.BypassedRows ?? 0,
            core?.Bursts ?? 0,
            core?.PendingPeakBytes ?? 0,
            core?.ReloadedBytes ?? 0,
            core?.Tables ?? 0,
            core?.Splits ?? 0,
            core?.SpilledParts ?? 0,
            (core?.SpilledBytes ?? 0) + run.SpilledBytes,
            LastKeyBlocks.ByRange,
            LastKeyBlocks.ByCode,
            LastKeyBlocks.Hashed,
            Stopwatch.GetElapsedTime(0, LastFirstBatchTicks))
        {
            CoreReason = core?.Reason switch
            {
                null => GroupCoreReason.None,
                CoreReason.Plan => GroupCoreReason.Asked,
                CoreReason.FirstRows => GroupCoreReason.FirstRows,
                CoreReason.Spread => GroupCoreReason.Spread,
                CoreReason.Projection => GroupCoreReason.Projection,
                _ => GroupCoreReason.Pressure,
            },
            TurnedAfterRows = core?.TurnedAfterRows ?? -1,
            SpilledRuns = run.SpilledRuns,
        };
    }

    /// <summary>The pairs of distinct counts the lanes of the last run laid for the merge to count (<see cref="LaidPairs{TValue}"/>), one met twice counted twice.</summary>
    internal long LastLaidPairs { get; set; }

    /// <summary>Called with the lanes' partitions once made, before the pass: what a test watches their tables by. Null but in tests.</summary>
    internal Action<AggregationPartition[]>? Watch { get; set; }

    /// <summary>Called with each lane under pressure as it is told ended, before its table is merged or left to another lane. Null but in tests.</summary>
    internal Action<AggregationPartition>? WatchEnd { get; set; }

    /// <summary>
    /// Whether the lanes' groups merge in parts (true) or in series (false), or as the merge weighs
    /// them (null, the default): the switch the tests force each merge with, whichever lane the
    /// queue gave most ranges.
    /// </summary>
    internal bool? MergeInParts { get; set; }

    /// <summary>The parts a merge in parts cuts the key space into, a power of two up to 256, or null for the merge's own count: the switch the bench sweeps them with.</summary>
    internal int? MergeParts { get; set; }

    /// <summary>
    /// The rows each slot folds before the next slot folds them, on the hashed path: a window whose
    /// groups, values and records stay in the first level of cache from one slot to the next
    /// (<see cref="DefaultFoldWindow"/>); 0 for the whole batch, the switch the bench compares them in.
    /// </summary>
    internal int? FoldWindow { get; set; } = DefaultFoldWindow;

    /// <summary>The window of <see cref="FoldWindow"/>: 2 048 rows, their groups, a column of values and the records they touch within the first level of cache of current cores.</summary>
    internal const int DefaultFoldWindow = 2_048;

    /// <summary>
    /// How a key of one fixed-width column finds its rows' groups on the hashed path: -1 a row at a
    /// time; 0 in two passes, each row's home slot with no branch on the keys, then the rows left in
    /// their order; more, in two passes whose first reads the slot that many rows on ahead of each row.
    /// The switch the bench sweeps the distance with. A key numbered by value goes by two passes too
    /// from 0, its pages read with no branch, and a row at a time at -1.
    /// </summary>
    internal int ProbeAhead { get; set; } = DefaultProbeAhead;

    /// <summary>
    /// The setting of <see cref="ProbeAhead"/>: two passes, no slot read ahead. Measured at degree 1, a
    /// read 16 to 64 rows ahead took 6 to 10 % off ten million keys in no order and off a key a row,
    /// nothing off a million, and added 2 to 8 % to keys in a row, at a stride, hot keys and ten rows a
    /// key (<c>vortex-queries --matrix small --switch probe:0:16</c>).
    /// </summary>
    internal const int DefaultProbeAhead = 0;

    /// <summary>
    /// The bytes of a lane's table of hashed keys past which, <see cref="ProbeAhead"/> left at its
    /// default, its first pass reads each slot <see cref="ReadAhead"/> rows ahead: the share of a private
    /// cache a lane's cache gets, past which every probe misses. Each run sets it from its lanes; none
    /// reads ahead before it does.
    /// </summary>
    internal long ReadAheadBytes { get; set; } = long.MaxValue;

    /// <summary>
    /// The rows ahead a lane's table read its slots once it outgrew <see cref="ReadAheadBytes"/>. Measured
    /// on an M4 Pro at fourteen lanes, every table read ahead: 16 rows took ×0.929 off db-benchmark's q3
    /// (10⁵ short texts, a lane's table of 2.4 MB) and nothing off q2 nor 10⁶ hashed keys, 32 rows
    /// ×0.939; keys in a row, at a stride or hot gave back 2 to 8 % at one lane, their tables in cache,
    /// which the size spares. Read ahead past the size alone: q3 ×0.963 and q7 ×0.947 at fourteen lanes,
    /// the rest flat; never the tuples of several columns, whose slot read ahead still leaves their 64
    /// bytes to compare: q10 ×1.015 at one lane.
    /// </summary>
    internal const int ReadAhead = 16;

    /// <summary>
    /// The bytes of a table past which it reads its slots ahead when its lane is the run's only one: on ARM64, where a slot
    /// is read ahead, the cache of the lane's cluster, <see cref="GroupCore.AloneCacheBytes"/>; on x64, where it is
    /// prefetched, the private cache of a core, a mebibyte on current ones. Measured on Zen 4 at one lane, keys at a stride
    /// prefetched took ×0.90 for 10⁵ of them (a table of 2.7 MB) and ×1.13 for 10⁴ (0.3 MB); at 32 lanes, prefetched past
    /// <see cref="GroupCore.LaneCacheBytes"/> as now, every table read ahead took ×1.01 to ×1.03.
    /// </summary>
    internal static long AloneReadAheadBytes => Sse.IsSupported ? 1L << 20 : GroupCore.AloneCacheBytes;

    private long _peakGroups;

    /// <summary>The most groups the plan's last run held at once (<see cref="AggregationQuery.PeakGroups"/>).</summary>
    internal long PeakGroups => Atomic.Read(ref _peakGroups);

    /// <summary>A run begins: it has held no group yet.</summary>
    internal void HoldsNoGroup() => Atomic.Write(ref _peakGroups, 0);

    /// <summary>
    /// The run held <paramref name="groups"/> at once, said by whichever part of it counted them: those that build its result
    /// ahead of its reader may be done before the pass that started them says its own.
    /// </summary>
    internal void Held(long groups)
    {
        long peak;
        while (groups > (peak = Atomic.Read(ref _peakGroups)) && Atomic.CompareExchange(ref _peakGroups, groups, peak) != peak)
        {
        }
    }

    /// <summary>
    /// Whether a blocking group by holds its groups once, in the parts of <see cref="GroupCore"/>,
    /// where its key travels in batches and its states lie in records: the switch that asks for the
    /// core whatever the lanes, which the tests and the bench measure it by.
    /// </summary>
    internal bool Core { get; set; }

    /// <summary>
    /// Whether a lane whose budget cannot let its table grow turns to the core rather than failing,
    /// where the core can hold the query's groups: on by default, off to measure or test the lanes'
    /// tables alone under a budget.
    /// </summary>
    internal bool CoreUnderPressure { get; set; } = true;

    /// <summary>
    /// Whether the groups of a query come in an order shuffled the same way for a process: on in the
    /// repository's tests, so that none relies on the order the engine happens to give groups no
    /// <c>OrderBy</c> sorts.
    /// </summary>
    internal static bool ShuffledOrder { get; set; }

    /// <summary>
    /// The batches a lane folds into its own table before it turns to the core, as if its budget could
    /// not let the table grow, or null to turn under pressure alone: the tests' way to turn every lane
    /// at a chosen point of the pass.
    /// </summary>
    internal int? CoreTurnAt { get; set; }

    /// <summary>
    /// Whether an integer key numbered by value over <see cref="ScatteredSpan"/> values or more, which a
    /// lane's first batch shows scattered over its span, takes the core on the core's lanes before a row
    /// is folded (<see cref="AggregationPartition.Judge"/>): its lanes' tables would each hold most of
    /// its groups, out of the cache. A file's zones, which bound each zone's values by their least and
    /// their greatest, read a key in the order of the rows with a sentinel, an anonymous 0 among growing
    /// identifiers, as covering its span; and a dataset reads none before its pass. False to leave the
    /// core to <see cref="Core"/> and to pressure alone.
    /// </summary>
    internal bool CoreScattered { get; set; } = true;

    /// <summary>
    /// Whether a hashed key, which nothing bounds before the pass, takes the core on its lanes once a
    /// lane's first <see cref="AggregationPartition.JudgedRows"/> rows were nearly all new groups: a key
    /// of a million values or more, which the lanes' tables would each hold. False to leave the core to
    /// <see cref="Core"/>, the zones and pressure.
    /// </summary>
    internal bool CoreOnNew { get; set; } = true;

    /// <summary>
    /// Whether the lanes that judge their key on their first rows start across the source, lane i at
    /// i / N of the queue, rather than all at its start: on by default, off for the tests and the bench
    /// to weigh it against the queue's order alone.
    /// </summary>
    internal bool Fan { get; set; } = true;

    /// <summary>
    /// The span of values from which a key its first batch shows scattered takes the core: measured at
    /// fourteen lanes, the core ×0.72 at 10⁶ random keys and ×0.52 at 10⁷, ×2.47 at 10⁵
    /// (<c>vortex-queries --matrix small --switch core</c>).
    /// </summary>
    internal const long ScatteredSpan = 1_000_000;

    /// <summary>
    /// The lanes from which the core holds the groups, or null for the core's own: below, each lane's
    /// table and the merge cost less (<see cref="GroupCore.Of"/>); 1 in the tests and the bench, which
    /// run the core at every degree.
    /// </summary>
    internal int? CoreLanes { get; set; }

    /// <summary>
    /// The groups a chunk of a top-k ranks at least (<see cref="GroupSelection.TopChunk"/>): fewer only in the tests, so that
    /// a few thousand groups rank in chunks.
    /// </summary>
    internal int TopChunkGroups { get; set; } = GroupSelection.TopChunk;

    /// <summary>The groups of a lane's cache in the core, or null for the core's own: tiny in the tests, so that every batch copies the cache.</summary>
    internal int? CoreCapacity { get; set; }

    /// <summary>The core's α forced (1, 2, 4, 8), or null for the one it derives from the lanes.</summary>
    internal int? CoreAlpha { get; set; }

    /// <summary>The entries a part holds pending at least before a burst, or null for the core's own.</summary>
    internal int? CoreFloor { get; set; }

    /// <summary>The groups past which a sub-table splits, or null for the core's own bound.</summary>
    internal int? CoreTableGroups { get; set; }

    /// <summary>The entries of a part's batch, or null for the core's own.</summary>
    internal int? CoreBatchEntries { get; set; }

    /// <summary>Called with the core once made, before a lane deposits to it: what a test holds its parts by. Null but in tests.</summary>
    internal Action<GroupCore>? CoreMade { get; set; }

    /// <summary>
    /// Whether the core under the governor spills parts to the query's scratch when its
    /// budget holds no more: on by default, off to test the refusal.
    /// </summary>
    internal bool CoreSpills { get; set; } = true;

    /// <summary>
    /// Whether the lanes write what they hold to the query's scratch when its budget holds it no more and
    /// the core cannot take it: on by default, off to test the refusal.
    /// </summary>
    internal bool LanesSpill { get; set; } = true;

    /// <summary>
    /// Whether a lane whose table the budget holds no more, while other lanes run, merges it into the table
    /// the retired lanes share and retires at its range's end, rather than write it to the scratch: on by
    /// default, off to weigh the two (<see cref="LaneRetirement"/>).
    /// </summary>
    internal bool LanesRetire { get; set; } = true;

    /// <summary>
    /// Whether a core, or a merge in parts, with no order nor window over its groups delivers them part
    /// by part, its first batch once its first part is applied or merged: on by default, off for the
    /// bench to weigh it against the delivery whole.
    /// </summary>
    internal bool CoreParted { get; set; } = true;

    /// <summary>
    /// Whether a top-k of many groups ranks them in chunks at once, then the chunks' candidates: on by
    /// default, off for the bench to weigh it against one ranking.
    /// </summary>
    internal bool TopInChunks { get; set; } = true;

    /// <summary>
    /// Whether a top-k on a column's largest or smallest value of each group keeps the lanes' best
    /// groups alone, dropping the rows past their frontier: on by default, off for the bench to weigh
    /// it against the group by of every group.
    /// </summary>
    internal bool TopOnExtremes { get; set; } = true;

    /// <summary>What the core tells of each group it makes as it makes it, a <c>Distinct</c>'s reader; null for none.</summary>
    internal CoreEmitter? Emitter { get; set; }

    /// <summary>
    /// Whether a <c>Distinct</c> of this plan, on several lanes, takes the core's path, each value told
    /// as it enters its part's set: on by default, off for the tests and the bench to weigh it against
    /// the values taken on the reader's thread.
    /// </summary>
    internal bool CoreDistinct { get; set; } = true;

    /// <summary>
    /// The rows from which a <c>Distinct</c> of this plan, on several lanes, reads its first rows on the reader's thread and
    /// judges from the values they hold whether lanes with an index each are worth the rest (<see cref="DistinctLanes"/>). A
    /// setting for the tests to take the lanes over a few rows, and the reader's thread over many.
    /// </summary>
    internal long DistinctLanesFrom { get; set; } = 1L << 19;

    /// <summary>
    /// The most bytes of a <c>Distinct</c>'s batches its core hands on ahead of the reader, held under the budget; past
    /// them, its appliers wait for the reader. A setting for the tests to meet that wait.
    /// </summary>
    internal long EmittedBytes { get; set; } = 64L << 20;

    /// <summary>
    /// Whether the core asked for (<see cref="Core"/>) is the lean one lanes turn to under pressure: α at 1,
    /// a part applied from 256 entries, batches of a kilobyte, its caches and batches sized on the
    /// budget: a <c>Distinct</c>'s, which tells its values as they enter their sets and spills under its
    /// budget.
    /// </summary>
    internal bool CoreLean { get; set; }

    /// <summary>The share of its rows a lane's cache finds below which the lane bypasses it, ε, or null for the core's own: 1 bypasses it always once it has filled, 0 never.</summary>
    internal double? CoreBypass { get; set; }

    /// <summary>The rows a lane's cache is judged over against ε, in capacities of the cache, or null for the core's own: ε's period.</summary>
    internal int? CoreBypassPeriod { get; set; }

    /// <summary>
    /// Whether the merge in parts of partitions that number one span of values by value cuts it by
    /// value: false to hash them as any other key, the switch the bench compares them with.
    /// </summary>
    internal bool MergeByValue { get; set; } = true;

    /// <summary>
    /// Whether a lane's key numbered by value over a span whose groups fit the private cache numbers it
    /// whole (<see cref="GroupKeys.NumberWhole"/>): false to number values as they first come, the switch
    /// the tests compare them with.
    /// </summary>
    internal bool NumberWhole { get; set; } = true;

    /// <summary>
    /// Whether a lane lays the pairs of a distinct count that its first rows foretell nearly all new, counted once the last
    /// row is read (<see cref="LaidPairs{TValue}"/>): false for a table of them, the switch the tests compare them with.
    /// </summary>
    internal bool LaysPairs { get; set; } = true;

    /// <summary>
    /// Whether the core pages a key numbered by value over a span no wider than the rows
    /// (<see cref="GroupCore.Paged"/>): false for sub-tables of hashes, the switch the tests and the bench
    /// compare them with.
    /// </summary>
    internal bool CorePages { get; set; } = true;

    /// <summary>The result a symbol stands for.</summary>
    /// <exception cref="InvalidOperationException">The symbol is a column, not an aggregate or a key.</exception>
    internal static ResultNode<T> Result<T>(Sym<T> symbol) => Result(symbol, []);

    /// <summary>The result a symbol of a grouped scan's lambda stands for: an aggregate, or a component of the key, known by identity.</summary>
    /// <exception cref="InvalidOperationException">The symbol is neither.</exception>
    internal static ResultNode<T> Result<T>(Sym<T> symbol, SymNode[] components)
    {
        if (symbol.Node is ResultNode<T> result)
        {
            return result;
        }

        int component = Array.IndexOf(components, symbol.Node);
        return component >= 0
            ? new KeyNode<T>(component, symbol.Node.ToString() ?? string.Empty)
            : throw new InvalidOperationException(
                $"'{symbol}' is neither an aggregate nor a component of the key: a result is an aggregate of the group, or g.Key.");
    }

    /// <summary>
    /// The slot of <paramref name="node"/>: the one aggregate of the plan it is the same as. A loop, where a
    /// predicate capturing the node made a closure and a delegate at each call: two a result column a
    /// part of the core's result, 1 024 a query of two aggregates.
    /// </summary>
    internal int IndexOf(IAggregateNode node)
    {
        for (int i = 0; i < Aggregates.Length; i++)
        {
            if (Aggregates[i].Identity.Equals(node.Identity))
            {
                return i;
            }
        }

        return -1;
    }

    private static void Add(List<IAggregateNode> aggregates, IAggregateNode aggregate)
    {
        if (!aggregates.Exists(known => known.Identity.Equals(aggregate.Identity)))
        {
            aggregates.Add(aggregate);
        }
    }

    /// <summary>The rows <paramref name="chosen"/> are read from, in the order first met, with the columns read from each.</summary>
    private static (IAggregateNode Row, int[] Columns)[] Rows(IChosenColumn[] chosen)
    {
        List<(IAggregateNode Row, List<int> Columns)> rows = [];
        for (int c = 0; c < chosen.Length; c++)
        {
            int row = rows.FindIndex(known => known.Row.Identity.Equals(chosen[c].Row.Identity));
            if (row < 0)
            {
                rows.Add((chosen[c].Row, []));
                row = rows.Count - 1;
            }

            rows[row].Columns.Add(c);
        }

        return [.. rows.ConvertAll(row => (row.Row, row.Columns.ToArray()))];
    }

    /// <summary>
    /// The index of the groups of one partition: a key of one column by its own index, of two to
    /// eight by their indexes' numbers packed into a word, or of five to eight texts and integers by
    /// the tuple of their values, of more by their values encoded into bytes.
    /// </summary>
    /// <param name="sorted">Whether the statistics say the key of one column is sorted.</param>
    /// <param name="facts">What the statistics say of each column, which a composite's parts and a bounded integer read.</param>
    /// <param name="account">The lane's account under its query's memory, which the key's tables grow from; null for tables nothing counts.</param>
    /// <param name="memory">
    /// The run's memory, the account's when not given: a key held as its tuples numbers its long texts once
    /// for the run, under it. Null for keys that only tell what they are.
    /// </param>
    internal GroupKeys CreateKeys(bool sorted, KeyFacts? facts = null, TableArrays? account = null, QueryMemory? memory = null) => Keys.Length switch
    {
        1 => Single(Keys[0], sorted, sorted ? null : facts?.Bounds[0], ProbeAhead, facts?.Rows ?? -1, account, ReadAheadBytes),
        2 or 3 or 4 when Raw(facts) is { } layout => layout.Bits <= 64 ? new RawKeys<ulong>(layout, account: account) : new RawKeys<UInt128>(layout, account: account),
        2 => new PackedKeys<ulong>(Keys, facts, account: account),
        3 or 4 => new PackedKeys<UInt128>(Keys, facts, account: account),
        <= 8 when Tuples && TupleLayout(memory ?? account?.Memory) is { } layout => new TupleKeys(layout, ProbeAhead, account),
        <= 8 => new PackedKeys<PackedTuple>(Keys, facts, account: account),
        _ when Array.Find(Keys, key => key.ListElement is not null) is { } list => throw list.Unsupported("a key of more than eight columns"),
        _ => new CompositeKeys(Keys, account),
    };

    /// <summary>
    /// Whether a key of five to eight text and integer columns is held as the tuple of its values
    /// (<see cref="TupleKeys"/>), which the core takes, rather than as the numbers its columns have in
    /// indexes of their own: false for those numbers, the switch the tests and the bench compare them with.
    /// </summary>
    internal bool Tuples { get; set; } = true;

    // Whether a tuple holds the key (null before it is asked); the layout of each run's tuples is kept by the run's memory:
    // its long texts numbered once for the run, the same in every lane, and dropped with it.
    private bool? _tuplesFit;

    /// <summary>
    /// The layout of the key's tuples for the run <paramref name="run"/> counts, the same for every lane of
    /// it; one of its own without a run, which only tells what the keys are. Null when a tuple cannot hold
    /// the key.
    /// </summary>
    private TupleLayout? TupleLayout(QueryMemory? run)
    {
        _tuplesFit ??= Aggregating.TupleLayout.Fits(Keys);
        if (_tuplesFit != true)
        {
            return null;
        }

        return run is null
            ? Aggregating.TupleLayout.Of(Keys, memory: null)
            : run.StateOf(this, static (plan, memory) => Aggregating.TupleLayout.Of(((AggregationPlan)plan).Keys, memory)!);
    }

    /// <summary>
    /// The layout of the key as the tuple of its values in one word, unless the statistics say a
    /// column is sorted, which hands its rows by range, or bound the
    /// columns' values to a product a table of groups holds: both <see cref="PackedKeys{TKey}"/>'s.
    /// </summary>
    private RawLayout? Raw(KeyFacts? facts)
    {
        if (RawLayout.Of(Keys) is not { } layout)
        {
            return null;
        }

        if (facts is not { } known)
        {
            return layout;
        }

        long product = 1;
        for (int p = 0; p < Keys.Length; p++)
        {
            if (known.Sorted[p])
            {
                return null;
            }

            if (product <= FixedKeys<int>.DirectValues)
            {
                product = known.Bounds[p] is { } bounds && bounds.Max >= bounds.Min && (ulong)(bounds.Max - bounds.Min) < (ulong)FixedKeys<int>.DirectValues
                    ? product * (bounds.Max - bounds.Min + 1)
                    : long.MaxValue;
            }
        }

        return product <= FixedKeys<int>.DirectValues ? null : layout;
    }

    /// <summary>The index of a key of one column.</summary>
    internal static GroupKeys Single(
        ColumnShape key, bool sorted, KeyBounds? bounds = null, int probeAhead = DefaultProbeAhead, long rows = -1, TableArrays? account = null, long aheadBytes = long.MaxValue) =>
        key.Kind switch
        {
            StorageKind.Primitive => key.PType switch
            {
                PType.I8 => new FixedKeys<sbyte>(key, sorted, bounds, probeAhead, rows, account: account, aheadBytes: aheadBytes),
                PType.I16 => new FixedKeys<short>(key, sorted, bounds, probeAhead, rows, account: account, aheadBytes: aheadBytes),
                PType.I32 => new FixedKeys<int>(key, sorted, bounds, probeAhead, rows, account: account, aheadBytes: aheadBytes),
                PType.I64 => new FixedKeys<long>(key, sorted, bounds, probeAhead, rows, account: account, aheadBytes: aheadBytes),
                PType.U8 => new FixedKeys<byte>(key, sorted, bounds, probeAhead, rows, account: account, aheadBytes: aheadBytes),
                PType.U16 => new FixedKeys<ushort>(key, sorted, bounds, probeAhead, rows, account: account, aheadBytes: aheadBytes),
                PType.U32 => new FixedKeys<uint>(key, sorted, bounds, probeAhead, rows, account: account, aheadBytes: aheadBytes),
                PType.U64 => new FixedKeys<ulong>(key, sorted, bounds, probeAhead, rows, account: account, aheadBytes: aheadBytes),
                PType.F16 => new FixedKeys<Half>(key, sorted, probeAhead: probeAhead, account: account, aheadBytes: aheadBytes),
                PType.F32 => new FixedKeys<float>(key, sorted, probeAhead: probeAhead, account: account, aheadBytes: aheadBytes),
                _ => new FixedKeys<double>(key, sorted, probeAhead: probeAhead, account: account, aheadBytes: aheadBytes),
            },
            StorageKind.ShortDecimal => new FixedKeys<long>(key, sorted, bounds, probeAhead, rows, account: account, aheadBytes: aheadBytes),
            StorageKind.Decimal => new FixedKeys<Int128>(key, sorted, probeAhead: probeAhead, account: account, aheadBytes: aheadBytes),
            StorageKind.Decimal256 => new FixedKeys<Vorticity.Types.Numerics.Int256>(key, sorted, probeAhead: probeAhead, account: account, aheadBytes: aheadBytes),
            StorageKind.Uuid => new FixedKeys<UInt128>(key, sorted, probeAhead: probeAhead, account: account, aheadBytes: aheadBytes),
            StorageKind.Bool => new BoolKeys(key),
            StorageKind.Bytes => new ShortTextKeys(key, sorted, probeAhead, account, aheadBytes),
            _ when key.ListElement is not null => new ListKeys(key, account),
            _ => throw key.Unsupported("a group key"),
        };
}

/// <summary>
/// What a run of an aggregation did: each lane's active time, the ranges it took and its groups at
/// the end of its pass, then the merge of the lanes' groups. Each lane counts on its own, in its
/// partition, and the counts are gathered at the end, so that no counter is shared between lanes.
/// </summary>
/// <param name="Lanes">Each lane's counts, in the order of its rows.</param>
/// <param name="MergeTicks">The merge's time, in <see cref="Stopwatch"/> ticks.</param>
/// <param name="MergeParts">The partitions merged into the first.</param>
/// <param name="StateBytes">
/// The bytes the groups held at the end of the merge, every lane's and the merge's own: their peak in
/// a run that keeps them all until then (<see cref="AggregationPartition.Footprint"/>). Under the core,
/// its sub-tables, the lanes' caches and every batch it made.
/// </param>
/// <param name="Core">What the core did, when it held the groups; null otherwise.</param>
internal sealed record AggregationRun(AggregationRun.Lane[] Lanes, long MergeTicks, int MergeParts, long StateBytes, CoreRun? Core = null)
{
    /// <summary>The groups of the lanes' tables the merge put into another table: every lane's but the largest's in series, every lane's by parts.</summary>
    internal long MergeEntries { get; init; }

    /// <summary>The runs the lanes wrote to their scratch when the budget held their tables no more and the core could not take them.</summary>
    internal int SpilledRuns { get; init; }

    /// <summary>The bytes of those runs.</summary>
    internal long SpilledBytes { get; init; }

    /// <summary>The bytes read back from them.</summary>
    internal long SpillReadBytes { get; init; }

    /// <summary>The reads of the scratch that took.</summary>
    internal long SpillReads { get; init; }

    /// <summary>What the query held of its budget's ceiling when the first run was written; -1 without one.</summary>
    internal double FirstSpillShare { get; init; } = -1;

    /// <summary>The most passes a part read back from those runs took, its distinct pairs a share at a time; 1 when every part fit at once.</summary>
    internal int MergePasses { get; init; } = 1;

    /// <summary>The run's counts with what <paramref name="spill"/> wrote and read, when it wrote anything.</summary>
    internal AggregationRun Spilled(SpillScope? spill) => spill is not { Runs: > 0 } ? this : this with
    {
        SpilledRuns = spill.Runs,
        SpilledBytes = spill.WrittenBytes,
        SpillReadBytes = spill.ReadBytes,
        SpillReads = spill.Reads,
        FirstSpillShare = spill.FirstShare,
        MergePasses = spill.MergePasses,
    };

    /// <summary>One lane's counts.</summary>
    /// <param name="ActiveTicks">The time its passes took, in <see cref="Stopwatch"/> ticks.</param>
    /// <param name="Ranges">The ranges of rows it read.</param>
    /// <param name="Groups">Its groups at the end of its pass, before the merge.</param>
    /// <param name="Rows">The rows it folded.</param>
    /// <param name="Arrays">The arrays its account handed out as its tables grew.</param>
    /// <param name="ArrayBytes">Their bytes.</param>
    /// <param name="CopiedBytes">The bytes its tables copied from an array into the one that replaced it.</param>
    internal readonly record struct Lane(long ActiveTicks, int Ranges, int Groups, long Rows = 0, long Arrays = 0, long ArrayBytes = 0, long CopiedBytes = 0);
}

/// <summary>An aggregation that has run: the merged states and keys, and the order of the groups.</summary>
internal sealed class AggregationOutcome
{
    private readonly AggregationPlan _plan;
    private readonly AggregateSlot[] _slots;
    private readonly ChosenValues[] _chosen;

    // The means read from the slots of sums, by the sum's slot, made on the first read.
    private AggregateSlot?[]? _views;

    /// <summary>The groups of <paramref name="keys"/> in their states, delivered in the first <paramref name="count"/> of <paramref name="order"/>, every one by default.</summary>
    internal AggregationOutcome(AggregationPlan plan, AggregateSlot[] slots, GroupKeys? keys, Block<int> order, int count = -1)
    {
        _plan = plan;
        _slots = slots;
        Keys = keys;
        Order = order;
        Count = count < 0 ? order.Length : count;
        _chosen = plan.Chosen.Length == 0 ? [] : new ChosenValues[plan.Chosen.Length];
        for (int c = 0; c < _chosen.Length; c++)
        {
            _chosen[c] = plan.Chosen[c].CreateValues();
        }
    }

    internal AggregationPlan Plan => _plan;

    /// <summary>Whether the growths' runs of points were settled once the pass was done (<see cref="GrowthReads"/>).</summary>
    internal bool RunsSettled { get; set; }

    /// <summary>What the result holds of its query's memory budget, until it is delivered; null for a result nobody counts.</summary>
    internal QueryMemory? Memory { get; set; }

    /// <summary>
    /// The partition whose tables are the result, a lane's alone or the largest a merge in series kept
    /// as it: its arrays go back to the pool once the result is delivered, for the next query.
    /// </summary>
    internal AggregationPartition? Kept { get; init; }

    /// <summary>The core whose sub-tables are the result read whole: their arrays go back to the pool once it is delivered.</summary>
    internal GroupCore? Core { get; init; }

    /// <summary>Whether <see cref="Order"/> is rented from the pool, which takes it back once the result is delivered.</summary>
    internal bool OrderLent { get; init; }

    private int _givenBack;

    /// <summary>
    /// Gives back what the result held of its query's budget: delivered, it is the caller's; and, once,
    /// the tables its accounts lent it and the order the pool lent it, its batches dead with the reads that took them.
    /// </summary>
    internal void Delivered()
    {
        Parts?.Close();

        // The rows the chosen rows' columns kept go back to the pool before the memory they are held under.
        LetChosen();
        if (Memory is { } memory)
        {
            _plan.LastPeakBytes = Math.Max(_plan.LastPeakBytes, memory.Peak);
            memory.Dispose();
        }

        if (Interlocked.Exchange(ref _givenBack, 1) == 0)
        {
            Kept?.Delivered();
            Core?.LetDelivered();
            if (OrderLent)
            {
                Blocks.Return(Order);
            }

            Blocks.ReturnBytes(Interlocked.Exchange(ref _operated, null));
        }
    }

    // The bytes of the block of groups the operators on groups left last, rented from the pool: given back with the
    // result. Its bytes alone, which one exchange swaps.
    private byte[]? _operated;

    /// <summary>
    /// Holds <paramref name="groups"/>, the groups an operator on groups left in a block of the pool, until the result is
    /// delivered; the block the operator before it left, which it read, goes back now, measured no more.
    /// </summary>
    internal void HoldOperated(Block<int> groups)
    {
        byte[]? previous = Interlocked.Exchange(ref _operated, groups.Bytes);
        if (previous is not null && !ReferenceEquals(previous, groups.Bytes))
        {
            Memory?.Measure(-(long)previous.Length);
            Blocks.ReturnBytes(previous);
        }
    }

    /// <summary>
    /// The parts of the result delivered after these groups, one at a time: a core's, applied in the
    /// background or written to the scratch, or a merge's in parts; null when the result is whole.
    /// </summary>
    internal ResultParts? Parts { get; set; }

    internal GroupKeys? Keys { get; private set; }

    /// <summary>
    /// The outcome pointed at <paramref name="keys"/>, its keys alone read: a <c>Distinct</c>'s, whose applier copies
    /// values from each sub-table it fills, or whose reader tells a spilled part's. One made for each copy was 8 MB a
    /// question of 4M values.
    /// </summary>
    internal void Over(GroupKeys keys) => Keys = keys;

    /// <summary>
    /// The groups in delivery order, its first <see cref="Count"/>; the one group of a scalar aggregation.
    /// An order rented from the pool is longer.
    /// </summary>
    internal Block<int> Order { get; }

    /// <summary>The groups delivered: the first ones of <see cref="Order"/>.</summary>
    internal int Count { get; }

    internal AggregateSlot SlotOf(IAggregateNode node)
    {
        int index = _plan.IndexOf(node);
        if (index >= 0)
        {
            return _slots[index];
        }

        // Made on the first read, which the chunks of a top-k may make at once.
        foreach ((AggregateIdentity mean, int sum) in _plan.Shares)
        {
            if (mean.Equals(node.Identity))
            {
                AggregateSlot?[] views = Volatile.Read(ref _views) ?? Interlocked.CompareExchange(ref _views, new AggregateSlot?[_slots.Length], null) ?? _views!;
                return Volatile.Read(ref views[sum]) ?? Interlocked.CompareExchange(ref views[sum], new MeanView((IMeanSlot)_slots[sum]), null) ?? views[sum]!;
            }
        }

        throw new InvalidOperationException($"'{node}' belongs to another aggregation.");
    }

    /// <summary>
    /// The values of the chosen rows let go, and what they held of the query's memory: a part of a result
    /// delivered part by part, once its batches are built.
    /// </summary>
    internal void LetChosen()
    {
        foreach (ChosenValues chosen in _chosen)
        {
            chosen.Release(Memory);
        }
    }

    /// <summary>
    /// The values of the chosen rows let go (<see cref="LetChosen"/>) once a batch is built of them, when memory is short: the
    /// next batch reads others, and a reader that stops there would hold both until it comes back.
    /// </summary>
    internal void LetBuiltChosen()
    {
        if (Memory is { IsShort: true })
        {
            LetChosen();
        }
    }

    /// <summary>The values of a column of chosen rows, as the last fetch left them.</summary>
    internal ChosenValues ChosenOf(IChosenColumn column)
    {
        IChosenColumn[] chosen = _plan.Chosen;
        for (int c = 0; c < chosen.Length; c++)
        {
            if (string.Equals(chosen[c].Key, column.Key, StringComparison.Ordinal))
            {
                return _chosen[c];
            }
        }

        throw new InvalidOperationException($"'{column}' belongs to another aggregation.");
    }
}

/// <summary>The aggregates of one range of rows, stepped batch by batch on the thread that reads the range.</summary>
internal sealed class AggregationPartition
{
    private readonly ColumnShape[] _columns;
    private readonly int[] _inputs;
    private readonly int _keyCount;
    private readonly int[] _nodes;

    // The column each aggregate takes its points in the order of, or -1; null when none does.
    private readonly int[]? _orders;

    /// <summary>The piece of the source the partition reads now, the range its lane took (<see cref="BatchInput.Piece"/>).</summary>
    internal int Piece { get; set; }

    // The column of distinct sketches of each distinct count's column a batch of states may hold, named at the first.
    private byte[]?[]? _distinctColumns;

    // The names of each measure's columns in a batch of states, made at the first batch.
    private StateNames?[]? _stateNames;

    // The filter of each aggregate, or -1, and the selection of each filter over the batch.
    private readonly int[] _filterOf;
    private readonly FilterMasks? _masks;
    private readonly GroupRanges _ranges = new GroupRanges();

    // The group of each row of a batch, rented from the pool and given back with the partition's groups
    // (Release): a lane's of 512 KB, made anew by every lane of every query, were 89 % of what a count and
    // a sum by 10³ keys allocated at fourteen lanes, 7.3 of 8.2 MB a query. The lane's admission counts it
    // (a batch's scratch).
    private ScratchBlock<int> _rowGroups;
    private long _batch;

    // The rows the slots fold together before the next window (AggregationPlan.FoldWindow).
    private readonly int _window;

    /// <summary>
    /// The bytes of records past which the slots fold a batch a window at a time: 1 MiB, the private
    /// second level of cache of a current core. Under it the
    /// records of every group stay in cache from one slot to the next anyway: in one process, windows
    /// cost a count and a float mean on ten thousand groups 3 %, records of 640 KiB, and won nothing
    /// before a hundred thousand.
    /// </summary>
    private const long WindowedBytes = 1024 * 1024;

    /// <summary>
    /// The bytes of records past which a window's records are asked of the caches before its rows are folded
    /// (<see cref="GroupRecords.Fetch"/>), those of more than <see cref="FoldedWords"/> words: 4 MiB, past the private cache of
    /// current cores. A float mean by a million values, 32 bytes a group, took 211 ms on one lane and 126 so.
    /// </summary>
    private const long FetchedBytes = 4L * 1024 * 1024;

    /// <summary>The words of a record whose fold, a load and a store or two, already leaves the core many rows' misses in flight.</summary>
    private const int FoldedWords = 2;

    /// <summary>
    /// The bytes of records past which a state of more than 16 bytes no longer carries the count in its
    /// pass: the count then folds first, alone, and the heavy pass finds its records in cache. Carried,
    /// the heavy pass reaches each record first, a miss to memory at the head of a long chain, and holds
    /// few rows in flight. Measured on 2e7 rows at one lane: a count and a float's mean ×0.78
    /// at 10⁶ groups (records of 40 MB) and ×0.84 at 10⁷, a count and its deviation ×0.68 at 10⁶; but
    /// ×1.07 to ×1.09 to 10⁵ (4 to 7 MB of records), which a large last level of cache holds.
    /// </summary>
    private const long CarriedBytes = 16L * 1024 * 1024;

    // The source's row the current batch starts at, which a chosen row keeps.
    private long _startRow;

    // What the partition makes its slots from: made again empty once it wrote them to a spill.
    private readonly AggregationPlan _plan;
    private readonly AggregateSlot?[] _settledSlots;
    private readonly ScanSource? _source;

    // The component of a composite key that streams, its own index, the component group of each
    // group and of each row of the batch: what tells a group a later row may still join from one
    // no row to come can.
    private int _streaming = -1;
    private GroupKeys? _componentKeys;
    private readonly GroupRanges _componentRanges = new GroupRanges();
    private ScratchBlock<int> _componentOf;
    private ScratchBlock<int> _componentRows;

    // What following the partition of the next range maps its groups and its component's values with.
    private ScratchBlock<int> _followMap;
    private ScratchBlock<int> _followComponents;

    // The rows the partition folded, and whether its groups had seen SettledRows each at the batch folded.
    private long _rowsFolded;
    private bool _settled = true;

    /// <summary>
    /// The rows a group has seen, on the mean, past which its extremes rarely move: the k-th value is a
    /// new maximum one time in k, which a branch predicts past a few dozen.
    /// </summary>
    private const int SettledRows = 32;

    // The blocks the zone maps settled in the partition's rows, the next to fold and the end.
    private ZoneSettling? _settling;
    private int _settledNext;
    private int _settledEnd;
    private ZoneSettling.Scratch? _settledScratch;

    /// <summary>
    /// A partition of <paramref name="plan"/>'s groups: under <paramref name="memory"/>, its arrays from a
    /// lane's account, or from <paramref name="arrays"/>, an account of its own counted by no query.
    /// </summary>
    internal AggregationPartition(
        AggregationPlan plan, AggregateSlot?[] settled, ColumnShape[] columns, int[] inputs, bool sorted, int streaming = -1, ScanSource? source = null, KeyFacts? facts = null,
        GroupKeys? keys = null, QueryMemory? memory = null, TableArrays? arrays = null)
    {
        Memory = memory;
        _arrays = arrays ?? (memory is null ? null : new TableArrays(memory));
        _turnAt = plan.CoreTurnAt;
        _plan = plan;
        _settledSlots = settled;
        _source = source;
        _columns = columns;
        _inputs = inputs;
        _orders = plan.TakesOrders ? AggregationEngine.OrderOf(plan, columns) : null;
        _keyCount = plan.Keys.Length;
        _nodes = new int[columns.Length];
        _filterOf = plan.Filters.FilterOf;
        _masks = plan.Filters.Filters.Length > 0 ? new FilterMasks(plan.Filters) : null;
        _gathers = _masks is null && plan.Chosen.Length == 0 && !plan.Ordered;
        _window = plan.FoldWindow is int window and > 0 ? window : int.MaxValue;

        // Under the query's memory, the records and a key of one fixed column grow from the lane's
        // account, which reserves each array before it comes.
        Slots = NewSlots(plan, settled, source, out GroupRecords? records, _arrays);
        Records = records;
        if (plan.Grouped && keys is null && streaming >= 0 && Few(facts))
        {
            foreach (AggregateSlot slot in Slots)
            {
                slot.FewGroups();
            }
        }

        // The plan's index of the groups, unless the caller brings another: a core's lane bypassing its cache.
        Keys = keys ?? (plan.Grouped ? plan.CreateKeys(sorted, facts, _arrays) : null);
        if (streaming >= 0 && _keyCount > 1)
        {
            _streaming = streaming;
            _componentKeys = AggregationPlan.Single(plan.Keys[streaming], sorted: true);
        }

        if (Keys is null)
        {
            for (int i = 0; i < Slots.Length; i++)
            {
                if (_inputs[i] != Settled)
                {
                    Slots[i].Ungrouped();
                }

                Slots[i].EnsureGroups(1);
            }
        }
    }

    internal AggregateSlot[] Slots { get; private set; }

    /// <summary>The records the slots whose states hold no reference share, a record a group; null when no slot has one.</summary>
    internal GroupRecords? Records { get; private set; }

    /// <summary>
    /// The lane's side of the query's core, which copies the partition into its batches when it fills;
    /// null without a core, or until the lane turns to it under pressure.
    /// </summary>
    internal LaneCore? Core
    {
        get => _core;
        init
        {
            // A lane on a core that spills takes past its budget in the middle of a batch, its cache
            // growing: its next deposit finds no room, and the core spills parts before the
            // lane's next batch. Refused, the lane failed the query when it met the budget first.
            _core = value;
            if (_arrays is not null && value is not null && value.Core.Spills)
            {
                _arrays.Overdraws = true;
            }
        }
    }

    /// <summary>
    /// The core the query turns to when its budget cannot let a lane's table grow; null for a partition
    /// that never turns to one.
    /// </summary>
    internal CorePressure? Pressure
    {
        get => _pressure;
        init
        {
            // A lane that can turn to the core takes past its budget in the middle of a batch, and turns at the next.
            _pressure = value;
            if (_arrays is not null && value is not null)
            {
                _arrays.Overdraws = true;
            }
        }
    }

    /// <summary>
    /// What the lane writes to the query's scratch when its budget holds its groups no more and the core
    /// cannot take them; null for a lane that never spills. Over the whole scan, a slot that holds a set
    /// of values spills alone (<see cref="AggregateSlot.SpillsAlone"/>), and its arrays may take past the
    /// budget within a batch, the lane spilling before the next.
    /// </summary>
    internal SpillScope? Spill
    {
        get => _spill;
        init
        {
            _spill = value;
            _spillsAlone = value is not null && Keys is null && Array.Exists(Slots, slot => slot.SpillsAlone);
            if (_spillsAlone && _arrays is not null)
            {
                _arrays.Overdraws = true;
            }
        }
    }

    private readonly SpillScope? _spill;
    private readonly bool _spillsAlone;

    /// <summary>The lanes the pass runs on, which grow their tables together: what a lane asks the budget for before a batch is that many times its own growth.</summary>
    internal int Lanes { get; init; } = 1;

    /// <summary>
    /// Whether the lane, over the whole scan, writes its slots' sets to the scratch before its next batch
    /// of <paramref name="rows"/> rows: an array it took past the budget in the batch before, or what its
    /// sets may take folding the batch, a doubling, that the budget would not grant on every lane at once.
    /// </summary>
    internal bool MustSpill(int rows)
    {
        if (!_spillsAlone || Memory is not { } memory || _arrays is not { } arrays)
        {
            return false;
        }

        if (arrays.Overdrawn)
        {
            return true;
        }

        long ahead = 0;
        long held = 0;
        foreach (AggregateSlot slot in Slots)
        {
            if (slot.SpillsAlone)
            {
                ahead += slot.GrowthAhead(rows);
                held += slot.Footprint;
            }
        }

        // A set that weighs less than the batch could make it take is kept: written, it would give back no room worth a run.
        return ahead > 0 && 2 * held >= ahead && !memory.CanGrow(ahead * Lanes);
    }

    /// <summary>The slots that spill alone write their sets to the lane's scratch, each emptied, its arrays given back.</summary>
    internal async ValueTask SpillAloneAsync(CancellationToken cancellationToken)
    {
        SpillBuffer buffer = SpillBuffer.Writing(Memory, Lanes);
        try
        {
            foreach (AggregateSlot slot in Slots)
            {
                if (slot.SpillsAlone)
                {
                    await slot.SpillAsync(_spill!, buffer, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            buffer.Release();
        }

        _arrays!.Relieved();
    }

    // The runs the lane wrote its table to, and what the tables it emptied held: their key blocks, their groups and their
    // bytes.
    private LaneRuns? _runs;
    private (long ByRange, long ByCode, long Hashed) _evictedBlocks;
    private long _evictedGroups;
    private long _evictedBytes;

    // Whether the lane found that the core cannot hold the query, its table written to the scratch instead
    // under pressure; and whether its keys are hashed since, as every table it makes again is.
    private bool _spilling;
    private bool _hashed;

    /// <summary>
    /// Whether the lane knows from its first batch that the core cannot hold the query, which a budget
    /// that cuts its batches finds out before the pass: it asks the budget for what its table would take
    /// folding a batch from then on. Without it, a lane asks for its arrays' doubling until it first
    /// turns, which a key numbered by value outgrows by the pages a batch meets: fourteen lanes of a
    /// distinct count by 10⁶ keys held twice a budget of 14 MiB before the first wrote its table.
    /// </summary>
    internal bool Spilling
    {
        init => _spilling = value;
    }

    /// <summary>The runs the lane wrote its table to; null when it wrote none.</summary>
    internal IEnumerable<SpillRun>? Runs => _runs?.All;

    /// <summary>Whether the first run's values are told already, a <c>Distinct</c>'s: it is kept apart from the others.</summary>
    internal bool FirstRunApart { get; init; }

    /// <summary>Whether the lane wrote its table to the scratch: the query's groups come back from the runs at the end.</summary>
    internal bool Evicted => _runs is not null;

    /// <summary>The groups and the bytes of the tables the lane emptied into its runs: what a group costs a table, which a part read back reserves by.</summary>
    internal (long Groups, long Bytes) EvictedTables => (_evictedGroups, _evictedBytes);

    /// <summary>The key blocks the lane grouped, by how: its table's, and those of the tables it emptied.</summary>
    internal (long ByRange, long ByCode, long Hashed) Blocks
    {
        get
        {
            (long range, long code, long hashed) = Keys?.Blocks ?? default;
            return (range + _evictedBlocks.ByRange, code + _evictedBlocks.ByCode, hashed + _evictedBlocks.Hashed);
        }
    }

    /// <summary>Whether the lane's table can go to a spill: a table that grows, its keys and every state of its slots in bytes.</summary>
    internal bool CanEvict => _streaming < 0 && TableSpills;

    private bool TableSpills
    {
        get
        {
            if (_spill is null || !_plan.LanesSpill || Keys is not { Spills: true } || Top is not null || _core is not null)
            {
                return false;
            }

            for (int i = 0; i < Slots.Length; i++)
            {
                if (_inputs[i] != Settled && !Slots[i].SpillsStates)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// The lane's table written to its scratch as a run, in sections, a section the groups whose key's
    /// hash has its top byte, each group with its key, its record and the states its slots keep apart;
    /// then let go, what it held of the budget given back, and made again empty from the lane's account.
    /// What moves is states: a group goes once, whatever its rows.
    /// </summary>
    /// <remarks>
    /// What writing takes, a page, a byte a group and the places of some of the groups, never waits for memory
    /// (<see cref="QueryMemory.Tool"/>): the lane would keep its whole table meanwhile. Another's writing is waited for behind
    /// <paramref name="waiting"/>, the lane's own piece of the pass by default.
    /// </remarks>
    internal async ValueTask EvictAsync(CancellationToken cancellationToken, MemoryStep? waiting = null)
    {
        DropUnmet();
        if (Keys is not { Count: > 0 } keys)
        {
            return;
        }

        QueryMemory memory = Memory!;
        LaneRuns runs = _runs ??= new LaneRuns(_spill!, Lanes) { FirstApart = FirstRunApart };
        int count = keys.Count;

        // One lane writes at a time: what writing takes past the budget is one lane's, given back with its table before the
        // next lane's.
        SemaphoreSlim gate = _spill!.Writing;
        Task turn = gate.WaitAsync(cancellationToken);
        using (MemoryStep.Behind(waiting ?? Step, turn))
        {
            await turn.ConfigureAwait(false);
        }
        try
        {
            // A section is written and read back whole: a group whose distinct pairs alone would make a large one goes in
            // shares of its values, a run each, an eighth of them at the least.
            long most = 4L * SpillBuffer.PageOf(memory, Lanes);
            foreach (AggregateSlot slot in Slots)
            {
                slot.WillWrite();
            }

            (int[] heavy, int shares) = HeavyGroups(count, ref most);
            for (int share = 0; share < shares; share++)
            {
                PairPass of = new PairPass(share, shares);
                SpillRun run = share == 0
                    ? await SpillRun.WriteAsync(
                        runs.File, count, keys.Sections, (placed, buffer) => WriteSection(placed, buffer, of, most),
                        heads: true, memory, Lanes, cancellationToken).ConfigureAwait(false)
                    : await SpillRun.WriteAsync(
                        runs.File, heavy.Length, sections => SectionsOf(keys, heavy, sections),
                        (placed, buffer) => WriteSection(Array.ConvertAll(placed.ToArray(), at => heavy[at]), buffer, of, most),
                        heads: true, memory, Lanes, cancellationToken).ConfigureAwait(false);
                runs.Add(run);
                _spill.Ran(run.Bytes);
            }

            _evictedGroups += count;
            _evictedBytes += Footprint;
            Emptied();
            await runs.GatherAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Whether the partition on the reader's thread of a <c>Distinct</c>, with no core to turn to, writes
    /// its index to the scratch before its next batch of <paramref name="rows"/> rows: an array it took
    /// past the budget in the batch before, or what its index would take were the batch all new values,
    /// which the budget would not grant. From the first call on, its arrays take past the budget within a
    /// batch rather than fail.
    /// </summary>
    /// <remarks>
    /// Never on one sorted column, whose index forgets each batch's values as it goes. On several, one of them sorted, once
    /// the values of one value of it are more than the budget holds: the index forgets no more, and goes as any other's.
    /// </remarks>
    internal bool MustEvict(int rows)
    {
        if (!TableSpills || Memory is null || _arrays is not { } arrays)
        {
            return false;
        }

        arrays.Overdraws = true;
        if (_streaming >= 0 && _componentKeys is null)
        {
            arrays.Relieved();
            return false;
        }

        _spilling = true;
        _coming = rows;
        if (!MemoryPressed())
        {
            return false;
        }

        _streaming = -1;
        _componentKeys = null;
        return true;
    }

    /// <summary>The most shares a table's heavy groups go to the scratch in, each a walk of their pairs.</summary>
    private const int MostShares = 8;

    /// <summary>
    /// The groups whose distinct pairs take more than <paramref name="most"/> bytes in a slot, and the shares of
    /// <paramref name="most"/> the heaviest goes to the scratch in, <see cref="MostShares"/> at most, which raise it.
    /// </summary>
    private (int[] Groups, int Shares) HeavyGroups(int count, ref long most)
    {
        long heaviest = 0;
        foreach (AggregateSlot slot in Slots)
        {
            for (int group = 0; slot.CountsPairs && group < count; group++)
            {
                heaviest = Math.Max(heaviest, slot.PairBytes(group));
            }
        }

        if (heaviest <= most)
        {
            return ([], 1);
        }

        most = Math.Max(most, heaviest / MostShares);
        List<int> heavy = [];
        for (int group = 0; group < count; group++)
        {
            foreach (AggregateSlot slot in Slots)
            {
                if (slot.CountsPairs && slot.PairBytes(group) > most)
                {
                    heavy.Add(group);
                    break;
                }
            }
        }

        return ([.. heavy], (int)((heaviest + most - 1) / most));
    }

    /// <summary>The sections of <paramref name="groups"/> alone, of those of every group.</summary>
    private static void SectionsOf(GroupKeys keys, int[] groups, Span<byte> sections)
    {
        byte[] every = new byte[keys.Count];
        keys.Sections(every);
        for (int i = 0; i < groups.Length; i++)
        {
            sections[i] = every[groups[i]];
        }
    }

    /// <summary>
    /// A section's groups: their keys, then their records, then the states each slot keeps apart, slot after slot. In a share
    /// past the first, the distinct pairs of the groups it is made for, beside states of no row, which merge nothing.
    /// </summary>
    private void WriteSection(ReadOnlySpan<int> groups, SpillBuffer buffer, PairPass share, long most)
    {
        if (groups.IsEmpty)
        {
            return;
        }

        Keys!.WriteKeys(groups, buffer);
        AggregateSlot[]? none = null;
        GroupRecords? records = Records;
        ReadOnlySpan<int> written = groups;
        if (share.Pass > 0)
        {
            none = NewSlots(_plan, _settledSlots, _source, out records);
            written = Numbers.Upto(groups.Length);
            records?.EnsureGroups(groups.Length);
        }

        records?.Write(written, buffer);
        for (int i = 0; i < Slots.Length; i++)
        {
            if (_inputs[i] == Settled || Slots[i].StateBytes != 0)
            {
                continue;
            }

            if (none is null || Slots[i].CountsPairs)
            {
                Slots[i].WriteStates(groups, buffer, share, most);
                continue;
            }

            none[i].EnsureGroups(groups.Length);
            none[i].WriteStates(written, buffer);
        }
    }

    /// <summary>Whether the lane retires at its range's end, its table merged into the retired lanes', and takes no more ranges.</summary>
    internal bool Retiring { get; private set; }

    /// <summary>
    /// The lane's table, which the budget holds no more while other lanes run: merged into the table the
    /// retired lanes share, the lane going on with an empty one to its range's end, then retiring
    /// (<see cref="LaneRetirement"/>); or, when that does not pay or the shared table cannot take it,
    /// written to the scratch.
    /// </summary>
    private async ValueTask RelieveAsync(CancellationToken cancellationToken)
    {
        if (_plan.LanesRetire)
        {
            (bool merged, bool retires) = await _spill!.Retirement.TakeAsync(this, Retiring, cancellationToken).ConfigureAwait(false);
            if (merged)
            {
                Retiring = retires;
                return;
            }
        }

        await EvictAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The retiring lane at its range's end: what its table holds since merged into the retired lanes', or written to the scratch.</summary>
    internal async ValueTask RetireAsync(CancellationToken cancellationToken)
    {
        if (Keys is { Count: > 0 } && !(await _spill!.Retirement.TakeAsync(this, retiring: true, cancellationToken).ConfigureAwait(false)).Merged)
        {
            await EvictAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>A partition of the lane's plan and memory that no lane folds into: the table retired lanes share.</summary>
    internal AggregationPartition Sibling() =>
        new AggregationPartition(_plan, _settledSlots, _columns, _inputs, sorted: false, source: _source, memory: Memory) { Spill = _spill, Lanes = Lanes };

    /// <summary>
    /// The lane's tables handed to <paramref name="retired"/> as they are, with the account they grew from
    /// and what they hold of the query's memory; the lane goes on with empty ones from an account of its own.
    /// </summary>
    internal void HandTo(AggregationPartition retired)
    {
        // What the tables it replaces held, little or nothing, given back first.
        retired.ReturnTables();
        retired.GiveBack();
        retired.Keys = Keys;
        retired.Slots = Slots;
        retired.Records = Records;
        _arrays?.Step = null;
        retired._arrays = _arrays;
        retired.Accounted = Accounted;
        retired.Measured = Measured;
        retired._hashed = _hashed;
        _arrays = Memory is { } memory ? new TableArrays(memory) { Overdraws = true, Step = Step } : null;
        Accounted = 0;
        Measured = 0;
        Renew();
    }

    /// <summary>
    /// The lane's table emptied once another holds its groups, or the scratch: in place, its arrays kept
    /// at their length and still counted, once its keys are hashed, so that the next table fills them
    /// without growing, while its question has the budget to itself; made again otherwise, hashed, what it held given back.
    /// </summary>
    /// <remarks>
    /// Kept whatever the budget had left, the arrays of an empty table were most of a small one: 5.2 MiB of 5.7, under which
    /// a lane wrote each 64 rows as a run that gave nothing back, 16,600 of them for a group by that needs 50. And kept while
    /// others shared the budget, they weighed a megabyte or two a lane that no one could have.
    /// </remarks>
    internal void Emptied()
    {
        if (_hashed && Memory is not { IsAlone: false })
        {
            Keys!.Keep([]);
            Records?.Keep([]);
            foreach (AggregateSlot slot in Slots)
            {
                slot.Clear();
            }

            // What it reserved for the sketches it let go of goes back too: kept, it left the next ones no room.
            TrimOutside();
            Recount();
            if (Memory is not { } memory || Pressing() is not (> 0 and long pressing) || memory.CanGrow(pressing))
            {
                _arrays?.Relieved();
                return;
            }
        }

        // The key blocks the table counted, kept: its keys go.
        (long range, long code, long hashed) = Keys!.Blocks;
        _evictedBlocks = (_evictedBlocks.ByRange + range, _evictedBlocks.ByCode + code, _evictedBlocks.Hashed + hashed);
        ReturnTables();
        GiveBack();
        Renew();
        _arrays?.Relieved();
    }

    /// <summary>
    /// Empty tables made again from the lane's account: the slots as the partition first made them, the keys
    /// hashed. A key numbered by value would take the pages of its span again after every run.
    /// </summary>
    private void Renew()
    {
        Slots = NewSlots(_plan, _settledSlots, _source, out GroupRecords? records, _arrays);
        Records = records;
        Keys = Keys!.ForSpill(_arrays);
        _hashed = true;
    }

    /// <summary>
    /// Whether the lane, one of the core's lanes on a hashed key, turns to the core when the groups its
    /// first <see cref="JudgedRows"/> rows made say a key of <see cref="TurnValues"/> values or more.
    /// </summary>
    internal bool TurnOnNew { get; init; }

    /// <summary>The rows after which a lane judges its key by the groups they made: a batch of the scan's at least.</summary>
    internal const long JudgedRows = 65_536;

    /// <summary>
    /// Whether the lane, one of the core's lanes on an integer key numbered by value over
    /// <see cref="AggregationPlan.ScatteredSpan"/> values or more, turns to the core when its first batch
    /// spreads over that span as a key in no order spreads (<see cref="Judge"/>): what the zones say
    /// before the pass, where a file has no zones that say it and a dataset none it reads.
    /// </summary>
    internal bool TurnOnSpread { get; init; }

    /// <summary>
    /// The share of the bins over its span that values drawn at random would fall in, from which a
    /// batch's values say the key lies scattered: a key in the order of the rows falls in a few bins, its
    /// own and the sentinels'; one in no order in about all of them.
    /// </summary>
    internal const double SpreadShare = 0.75;

    // Whether the lane's first batch was judged (Judge).
    private bool _spreadJudged;

    /// <summary>
    /// A range the lane read, begun at <paramref name="started"/> (a <see cref="Stopwatch"/> timestamp), ended: its
    /// settled blocks folded, its time and the groups counted. Here, not in the lane's async method: code the JIT has
    /// not optimized keeps what it read into a temporary until the method returns, and a lane that resumed on a read's
    /// completion returns only once the merge and the first batch of its reader ran above it, on its stack. A merge in
    /// series drops the other lanes' keys, which that temporary kept alive.
    /// <para>
    /// The lane's first range ended before <see cref="JudgedRows"/> rows: it judges its key on that range's
    /// rows alone, rather than on rows the queue hands it next, which come from elsewhere in the source
    /// and differ from one run to the next. The ranges near the queue's end are the shortest, and a fan
    /// starts a lane there.
    /// </para>
    /// </summary>
    internal void RangeEnded(long started)
    {
        Finish();
        ActiveTicks += Stopwatch.GetTimestamp() - started;
        Ranges++;
        GroupsAtEnd = Keys?.MetGroups ?? 1;
        if (TurnOnNew && !_judged && Ranges == 1 && _rowsFolded > 0 && Pressure is { } pressure && Keys is { NumberedByValue: false } keys)
        {
            _judged = true;
            if (EstimatedValues(_rowsFolded, keys.Count) >= TurnValues)
            {
                pressure.Outgrew(CoreReason.FirstRows, _rowsFolded);
            }
        }
    }

    /// <summary>
    /// Judges the key on the lane's first batch, before a row of it is folded: its selected values
    /// placed in 4 096 bins over the span, a bit each, and compared to the B (1 − e^(−n/B)) of B bins n
    /// values drawn at random would fall in. Past <see cref="SpreadShare"/> of them, the lane turns to the
    /// core with its table empty. Once a lane, a read of its key column and a bit a row; the bins, not the
    /// values' least and greatest, so that a sentinel adds a bin and no more. Numbered by value, the
    /// lane's table would otherwise allocate a page of its span for nearly every value of that batch,
    /// ten million values a span of 2 442 pages, and lay them all out only to empty them.
    /// </summary>
    internal void Judge(RecordBatch batch)
    {
        if (TurnOnNew && !_sampled && batch.SelectedRows > 0)
        {
            JudgeSample(batch);
        }

        if (!TurnOnSpread || _spreadJudged || Keys is not { NumberedByValue: true } keys || batch.RowCount == 0 || batch.SelectedRows == 0)
        {
            return;
        }

        _spreadJudged = true;
        CanonicalArena arena = batch.Arena;
        int node = FilterEvaluator.Resolve(arena, batch.RootIndex, _columns[0].Field, batch.RowCount);
        while (arena.RecordRef(node).Kind == CanonicalKind.Extension)
        {
            node = arena.GetNode(node).StorageIndex;
        }

        // The map of the first batch's values over the span, 4 096 bits, on the stack: it is read once.
        Span<ulong> map = stackalloc ulong[4096 / 64];
        if (keys.Spread(arena, [node], batch.RowCount, batch.SelectionWords, AggregationPlan.ScatteredSpan, map) is not { } spread || spread.Values == 0)
        {
            return;
        }

        double drawn = spread.Bins * -double.ExpM1(-(double)spread.Values / spread.Bins);
        if (spread.Set >= SpreadShare * drawn)
        {
            Pressure!.Outgrew(CoreReason.Spread, _rowsFolded);
        }
    }

    /// <summary>The rows of a lane's first batch whose keys judge a hashed key before the batch is folded (<see cref="JudgeSample"/>).</summary>
    internal const int SampledRows = 8_192;

    // Whether the lane judged its key on a sample of its first batch (JudgeSample).
    private bool _sampled;

    /// <summary>
    /// Judges a hashed key on the lane's first batch, before a row of it is folded: the groups its first
    /// <see cref="SampledRows"/> rows make in the lane's own table, no value folded, and the values of a
    /// uniform key that makes as many (<see cref="EstimatedValues"/>). Past <see cref="TurnValues"/>, every
    /// lane turns to the core with its table nearly empty, those groups' states still empty. Folded first,
    /// the batch grew each lane's table to its rows, nearly all new, its arrays doubled some fourteen times,
    /// then emptied into the core and dropped: 400 of the 490 MB a hashed key of 3.3M values over 4M rows
    /// allocated a query at fourteen lanes. A key of fewer values keeps its table, the batch's rows finding
    /// there the groups the sample made, and is judged on its first rows like any other. 8 192 rows
    /// tell 10⁵ values from 10⁶: about 335 repeats against 34.
    /// </summary>
    private void JudgeSample(RecordBatch batch)
    {
        _sampled = true;
        int rows = batch.RowCount;
        if (rows < SampledRows || Keys is not { NumberedByValue: false, Count: 0, EntryBytes: > 0 } keys || Pressure is not { Outgrown: false } pressure)
        {
            return;
        }

        // The rows a filter keeps among the first ones: a filter that keeps few leaves the key to its first rows.
        ReadOnlySpan<ulong> selection = batch.SelectionWords;
        int sampled = SampledRows;
        if (!selection.IsEmpty)
        {
            selection = selection[..(SampledRows >> 6)];
            sampled = 0;
            foreach (ulong word in selection)
            {
                sampled += BitOperations.PopCount(word);
            }

            if (sampled < SampledRows / 2)
            {
                return;
            }
        }

        CanonicalArena arena = batch.Arena;
        for (int c = 0; c < _keyCount; c++)
        {
            int node = FilterEvaluator.Resolve(arena, batch.RootIndex, _columns[c].Field, rows);
            while (arena.RecordRef(node).Kind == CanonicalKind.Extension)
            {
                node = arena.GetNode(node).StorageIndex;
            }

            _nodes[c] = node;
        }

        if (_rowGroups.Length < SampledRows)
        {
            RentRowGroups(SampledRows);
        }

        _ranges.Clear();
        keys.Assign(arena, _nodes.AsSpan(0, _keyCount), SampledRows, selection, _rowGroups, _ranges);
        for (int i = 0; i < Slots.Length; i++)
        {
            Slots[i].EnsureGroups(keys.Count);
        }

        if (EstimatedValues(sampled, keys.Count) >= TurnValues)
        {
            pressure.Outgrew(CoreReason.FirstRows, _rowsFolded);
        }
    }

    /// <summary>
    /// The groups, nulls included, the statistics bound the key of a streaming group by to at most for
    /// its slots to take the shape of few groups (<see cref="AggregateSlot.FewGroups"/>): a distinct
    /// count's set by group, which costs an object and 32 slots a group where pairs cost none, and which
    /// the groups a batch closes leave to those it opens. Measured at one lane, the distinct users of each
    /// of 365 days over 20M visits took 155 ms in sets, 221 in pairs. A group by that
    /// waits for the end of its pass keeps pairs: on a key of 10³ values over 4M rows, a thousand sets a
    /// lane, each doubling from 32 slots, took ×1.05 the pairs' time at one lane and ×2.2 at fourteen,
    /// their arrays a third of a gigabyte a query.
    /// </summary>
    internal const long FewGroups = 4_096;

    /// <summary>Whether the statistics bound every column of the key, and their product, nulls included, to <see cref="FewGroups"/> at most.</summary>
    private static bool Few(KeyFacts? facts)
    {
        if (facts is not { } known || known.Bounds.Length == 0)
        {
            return false;
        }

        long groups = 1;
        foreach (KeyBounds? bounds in known.Bounds)
        {
            if (bounds is not { } span || span.Max < span.Min || (ulong)(span.Max - span.Min) >= FewGroups)
            {
                return false;
            }

            groups *= span.Max - span.Min + 2;
            if (groups > FewGroups)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The rows a lane must have in hand, the source's shared among the lanes, for its key to be judged:
    /// with fewer, its table stays small and its merge cheap, which the core's fixed costs do not repay.
    /// Measured at fourteen lanes: 286 000 rows a lane of a million uuids took the core 0.55 times the
    /// lanes' tables, 143 000 of 1.8M pairs of integers 2.97 times (<c>vortex-queries --switch core</c>).
    /// </summary>
    internal const long LaneRows = 200_000;

    /// <summary>
    /// The values of a key from which a lane turns: between 10⁵, where the core took 2.5 times the
    /// lanes' tables at fourteen lanes, and 10⁶, where it took 0.42 to 0.72 of them.
    /// </summary>
    internal const double TurnValues = 500_000;

    /// <summary>
    /// The distinct values that <paramref name="expected"/> rows of a uniform column will make, whose first
    /// <paramref name="rows"/> made <paramref name="values"/> (<see cref="EstimatedValues"/>).
    /// </summary>
    internal static long ForetoldValues(long rows, long values, long expected)
    {
        double universe = EstimatedValues(rows, values);
        return double.IsPositiveInfinity(universe) ? expected : (long)Math.Min(expected, universe * -double.ExpM1(-expected / universe));
    }

    /// <summary>
    /// The values of a uniform key whose <paramref name="rows"/> draws made <paramref name="groups"/>
    /// distinct ones: the <c>K</c> of <c>groups = K (1 − e^(−rows / K))</c>, found by halving its range;
    /// infinite when every row made a group. A key whose rows favour some values reads as fewer.
    /// </summary>
    internal static double EstimatedValues(long rows, long groups)
    {
        if (groups >= rows)
        {
            return double.PositiveInfinity;
        }

        double low = groups;
        double high = (double)rows * rows;
        for (int step = 0; step < 64 && high - low > 1; step++)
        {
            double middle = Math.Sqrt(low * high);
            if (middle * -double.ExpM1(-rows / middle) < groups)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    // Whether the lane judged its first rows (TurnOnNew).
    private bool _judged;

    // Whether the partition reserved its table for the groups its first rows foretold (Foretell).
    private bool _foretold;

    /// <summary>The rows the partition expects to fold, the source's shared among the lanes; -1 when unknown.</summary>
    internal long ExpectedRows { get; init; } = -1;

    /// <summary>
    /// Once <see cref="JudgedRows"/> rows are folded, a table of a hashed key reserves the groups its first
    /// rows foretell for the rows the partition expects: those a uniform key of <see cref="EstimatedValues"/>
    /// values makes from them, as its budget lets it. Grown by doubling, the table placed every group again
    /// at each step, a sixth of a group by of 1.8M pairs of integers. First rows all new reserve the index
    /// for every row new and the keys and their states for half (<see cref="GroupKeys.ReserveAllNew"/>):
    /// at one lane, 10⁶ names over 2M rows, each once then all again, held 66.6 MB rather than 101.9, the
    /// bytes' 66.3, and db-benchmark's q10, every row new, 899 MB rather than 989, both in the same time.
    /// </summary>
    private void Foretell()
    {
        _foretold = true;
        if (Keys is not { NumberedByValue: false } keys || keys.Count == 0 || ExpectedRows <= _rowsFolded)
        {
            return;
        }

        // A lane its first rows turn to the core reserves nothing: its table goes.
        double values = EstimatedValues(_rowsFolded, keys.Count);
        if (TurnOnNew && values >= TurnValues)
        {
            return;
        }

        long groups = ForetoldValues(_rowsFolded, keys.Count, ExpectedRows);
        if (groups < 2L * keys.Count || groups > int.MaxValue / 4)
        {
            return;
        }

        // What the partition takes a group now, its slack included, times the groups foretold and an eighth,
        // on every lane: a few groups past an estimate that held them all doubled the keys and their states
        // at the end of the pass. Without the eighth when the budget does not hold it on every lane, and
        // past what it grants them all, the table grows by doubling: four lanes that each checked their own
        // room took it together, and the last overdrew the budget.
        long perGroup = Footprint / keys.Count;
        long room = groups + (groups / 8);

        // First rows all new are every row new to the end, or a key whose values come back later, at most
        // half as many groups as rows: the same first rows. A lane alone folds the source's rows and holds
        // no more groups than rows, where the eighth would go past them.
        bool allNew = double.IsPositiveInfinity(values);
        if (allNew && Lanes == 1)
        {
            room = Math.Min(room, ExpectedRows);
        }

        if (Memory is { } memory)
        {
            if (!memory.CanGrow(perGroup * room * Lanes))
            {
                room = groups;
            }

            if (!memory.CanGrow(perGroup * room * Lanes))
            {
                return;
            }
        }

        // The index, which places every group again as it grows, takes the room of every row new; the keys
        // and their states half, which double once if every row stays new. 10⁶ names over 2M rows, each once
        // then all again, foretold as 2M at one lane, held 2.25M keys and states.
        if (allNew)
        {
            keys.ReserveAllNew((int)room);
            Records?.ReserveAllNew((int)room);
        }
        else
        {
            keys.Reserve((int)room);
            Records?.Reserve((int)room);
        }
    }

    /// <summary>
    /// Whether nothing reads the partition's states before the merge that ends its pass: a slot may leave to it what it would
    /// do at each row (<see cref="AggregateSlot.Foretell"/>). Never with a top or the core, which read them as the rows go.
    /// </summary>
    internal bool LaysPairs { get; init; }

    /// <summary>The pairs the partition's slots left the merge to count (<see cref="IPairedSlot.Laid"/>).</summary>
    internal long LaidPairs
    {
        get
        {
            long pairs = 0;
            foreach (AggregateSlot slot in Slots)
            {
                pairs += slot is IPairedSlot { Laid: true } paired ? paired.Pairs : 0;
            }

            return pairs;
        }
    }

    // Whether the slots were told of the rows to come (ForetellSlots).
    private bool _slotsForetold;

    /// <summary>
    /// Once <see cref="JudgedRows"/> rows are folded in every slot, each reserves what they foretell of it for the rows
    /// the partition expects (<see cref="AggregateSlot.Foretell"/>).
    /// </summary>
    private void ForetellSlots()
    {
        _slotsForetold = true;
        if (ExpectedRows <= _rowsFolded || Keys is { MetGroups: 0 })
        {
            return;
        }

        long groups = Keys is null ? 1 : ForetoldValues(_rowsFolded, Keys.MetGroups, ExpectedRows);
        for (int i = 0; i < Slots.Length; i++)
        {
            if (_inputs[i] != Settled)
            {
                Slots[i].Foretell(_rowsFolded, ExpectedRows, groups, Memory, Lanes, LaysPairs && _core is null);
            }
        }
    }

    private readonly CorePressure? _pressure;

    /// <summary>The query's memory, in which the partition reserves what its groups hold; null for a partition that does not count them.</summary>
    internal QueryMemory? Memory { get; }

    private LaneCore? _core;

    // The plan's batch to turn to the core at, in the tests, and the batches folded so far.
    private readonly int? _turnAt;
    private int _folded;

    // The lane's account under the query's memory, which the arrays of its tables come from, each
    // reserved before it is allocated; null without the query's memory. A lane turning to the core
    // takes its cache's.
    private TableArrays? _arrays;

    /// <summary>
    /// The lane's own piece of the pass while it reads (<see cref="Reads"/>): what it waits for memory with between two
    /// batches, and whose memory held ahead its tables and its batches draw on first; null outside of it.
    /// </summary>
    internal MemoryStep? Step { get; private set; }

    /// <summary>The lane reads its ranges until disposed, a piece of its query's work that goes on by itself (<see cref="MemoryStep"/>); nothing without the query's memory.</summary>
    internal Reading Reads()
    {
        StepIs(Memory?.Step());

        // A batch begun is folded to its end, past the budget rather than refused in the middle: the lane gives back, or
        // waits, before the next.
        _arrays?.Overdraws = true;
        return new Reading(this);
    }

    private void StepIs(MemoryStep? step)
    {
        Step = step;
        _arrays?.Step = step;
        _core?.Step = step;
    }

    /// <summary>A lane's reading (<see cref="Reads"/>), ended once disposed.</summary>
    internal readonly struct Reading(AggregationPartition lane) : IDisposable
    {
        public void Dispose()
        {
            MemoryStep? step = lane.Step;
            lane.StepIs(null);
            step?.Dispose();
        }
    }

    /// <summary>
    /// What folding <paramref name="rows"/> rows takes at most, were they all new groups: what the lane's table grows by, and
    /// the batches its cache is copied into.
    /// </summary>
    private long MostFor(int rows) => GrowthFor(rows) + (_core?.FlushBytes((Keys?.Count ?? 0) + rows) ?? 0);

    /// <summary>
    /// Whether the lane folds a batch of <paramref name="rows"/> rows whole: there is room for the most it may take, which no
    /// other lane goes on by and it holds nothing of (<see cref="MemoryStep.Sees"/>), or it holds that much ahead now
    /// (<see cref="MemoryStep.Holds"/>).
    /// Folded in parts otherwise (<see cref="ProcessInPartsAsync"/>).
    /// </summary>
    /// <remarks>
    /// A batch of 75,000 rows may be that many new groups, or none: held ahead whatever the room, that much was five times
    /// what a group by of a thousand groups holds. Looked at alone, 256 lanes found the same room, and took it all.
    /// </remarks>
    internal bool FoldsWhole(int rows)
    {
        if (Step is not { } step)
        {
            return true;
        }

        if (Stuck)
        {
            return false;
        }

        long most = MostFor(rows);
        if (most <= 0 || step.Sees(most))
        {
            return true;
        }

        Stock(rows);
        return step.Holds(MostFor(rows));
    }

    /// <summary>The core's batches no lane fills taken for the lane, as many as <paramref name="rows"/> rows may need: what it then asks memory for is what they lack.</summary>
    private void Stock(int rows) => _core?.Stock((Keys?.Count ?? 0) + rows);

    /// <summary>
    /// The fewest rows a batch is cut into for want of memory: a word of its selection. A part asks for the room of as many new
    /// groups as it has rows, which most rows are not: a table at the size of its groups has that much room free, and folds the
    /// rest of its rows for good without asking. Cut no lower than 4,096 rows, a group by of a hundred groups that weigh 30 KiB
    /// wrote them to the scratch 977 times under a budget of a megabyte, 25 times as long as from memory.
    /// </summary>
    private const int LeastPartOfBatch = 64;

    /// <summary>
    /// Folds <paramref name="batch"/> in parts, for want of the memory it could take whole: each half as many rows as the one
    /// refused, down to the fewest, whose memory alone is waited for, and twice as many as the one folded. Between two parts the lane does what it does between two
    /// batches: it turns to the core, spills, waits for its stacks to be applied.
    /// </summary>
    internal async ValueTask ProcessInPartsAsync(RecordBatch batch, CancellationToken cancellationToken)
    {
        MemoryStep step = Step!;
        int rows = batch.RowCount;

        // A batch of states, a few rows that stand for many, goes whole.
        int least = batch.CarriesStates ? rows : LeastPartOfBatch;
        int most = rows;
        int from = 0;
        CanonicalArena cut = new CanonicalArena(64, QueryMemory.AccountOf(Memory));
        RecordBatch? part = null;
        try
        {
            while (from < rows)
            {
                int count = Math.Min(most, rows - from);
                Stock(count);
                if (Stuck || !(step.Holds(MostFor(count)) || step.Sees(MostFor(count))))
                {
                    if (Keys?.LeavePages(count) == true)
                    {
                        // Numbered by value, its rows might each ask for a page: hashed, they ask for their own room alone.
                        continue;
                    }

                    if (count > least)
                    {
                        // A multiple of 64: a word of the batch's selection.
                        most = Math.Max(least, ((count / 2) + 63) & ~63);
                        continue;
                    }

                    await HoldAsync(count, cancellationToken).ConfigureAwait(false);
                }

                if (count == rows)
                {
                    Process(batch);
                }
                else
                {
                    part?.Dispose();
                    cut.ResetKeepingBlocks();
                    part = batch.Part(from, count, cut, part);
                    Process(part);
                }

                step.GiveBackAhead();
                from += count;
                most = 2 * count;
                if (from < rows)
                {
                    await CatchUpAsync(cancellationToken).ConfigureAwait(false);
                    await RelieveBeforeAsync(Math.Min(most, rows - from), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            part?.Dispose();
            cut.Reset();
        }
    }

    /// <summary>
    /// What a lane under pressure does before it folds <paramref name="rows"/> more rows: it turns to the core, or spills what
    /// spills alone. On tasks, never a thread.
    /// </summary>
    internal ValueTask RelieveBeforeAsync(int rows, CancellationToken cancellationToken) =>
        MustTurn(rows) ? TurnAsync(cancellationToken) : MustSpill(rows) ? SpillAloneAsync(cancellationToken) : default;

    /// <summary>
    /// What a lane waits for once it folded a batch: a stack its core could not apply, whose table given back it waits for; and
    /// the values its bursts told a <c>Distinct</c>'s reader, past what may wait for it, where a burst under its part's lock
    /// could not wait.
    /// </summary>
    internal async ValueTask CatchUpAsync(CancellationToken cancellationToken)
    {
        if (Core is { Starved: true })
        {
            await RoomAsync(cancellationToken).ConfigureAwait(false);
        }

        if (Emitter is { Overflowing: true } emitter)
        {
            await emitter.ReaderAsync(Memory, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Whether <see cref="CatchUpAsync"/> has anything to wait for.</summary>
    internal bool Behind => Core is { Starved: true } || Emitter is { Overflowing: true };

    /// <summary>
    /// The most bytes of a question's groups that go on past a budget others fill rather than to the scratch, a sixteenth of the
    /// budget when that is less.
    /// </summary>
    private const long MostKeptPast = 1L << 20;

    /// <summary>
    /// Whether the groups the lane can write to the scratch, the core's, or its table's, weigh too little to be worth a run: the
    /// lanes' together a sixteenth of the budget at most, or a lane's less than <see cref="SpillRun.LeastBytes"/>.
    /// </summary>
    private bool WeighsLittle
    {
        get
        {
            long least = Math.Min(Memory!.Ceiling / 16, MostKeptPast);
            return _core is { } lane
                ? lane.Core.HeldBytes < Math.Max(SpillRun.LeastBytes, least)
                : TableBytes < Math.Max(SpillRun.LeastBytes, least / Math.Max(1, Pressure?.Running ?? Lanes));
        }
    }

    /// <summary>
    /// What the lane's table holds: the blocks of its account, and what lies apart from them, a sketch's own arrays, as last
    /// read. By the blocks alone, a lane whose hundred sketches weighed a megabyte and a half was never worth a run, and grew
    /// past the budget by all of them.
    /// </summary>
    private long TableBytes => (_arrays?.Out ?? 0) + Measured;

    /// <summary>
    /// Holds what <paramref name="rows"/> rows may take (<see cref="MostFor"/>), in the budget's line. The groups the lane can
    /// write to the scratch meanwhile, its table or the core's, go there when an older question needs their room, and when
    /// nothing else goes on that would make the lane's: once they weigh a sixteenth of the budget, and all of them. Written
    /// at each refusal, under a budget others hold whole, the groups of a million rows go there 64 rows at a time, in 20 s.
    /// </summary>
    private async ValueTask HoldAsync(int rows, CancellationToken cancellationToken)
    {
        MemoryStep step = Step!;
        bool gave = true;
        long given = 0;
        while (gave && (Gives || given > 0))
        {
            Stock(rows);
            long holds = _core?.Core.HeldBytes ?? TableBytes;
            if (await step.RoomAsync(given + MostFor(rows), cancellationToken, gives: Gives ? holds : 0).ConfigureAwait(false))
            {
                return;
            }

            if (!step.ToldToGive && (given > 0 || WeighsLittle))
            {
                break;
            }

            // Told to give back what it held, for an older question, it goes on once there is room for as much: on the first
            // bytes that came free, 32 questions each took a little again, and the first of them had them all write it anew.
            given = step.ToldToGive ? holds : 0;
            gave = await GiveAsync(step, cancellationToken).ConfigureAwait(false);
        }

        Stock(rows);
        long most = MostFor(rows);
        if (!Stuck)
        {
            // Told no, it goes on with nothing ahead: were every row a new group is a bound, not what the rows will take, and
            // past the budget each array is counted as it comes. The first groups of an order that weigh on the budget by
            // themselves go no further: the question is asked again of every group, which go to the scratch.
            if (!await step.RoomAsync(most, cancellationToken).ConfigureAwait(false) && Top is not null && (_plan.LanesSpill || _plan.CoreSpills)
                && TableBytes > MostOfTop)
            {
                throw TopRefused(most);
            }

            return;
        }

        if (!await step.HoldAsync(Math.Max(1, most), cancellationToken).ConfigureAwait(false))
        {
            // Nothing else goes on, and it holds nothing it can write aside: the process does not hold its groups. The first
            // groups of an order, which are no more than a top keeps (KeyTop.MostKept), go to their end all the same.
            if (Top is null)
            {
                throw Memory!.Exceeded("group by", Keys?.Count ?? 1, most);
            }

            if (_plan.LanesSpill || _plan.CoreSpills)
            {
                throw TopRefused(most);
            }
        }

        _arrays!.Relieved();
    }

    /// <summary>
    /// What a lane's first groups of an order may weigh for it to go on past the budget: a sixteenth of the ceiling, and of its
    /// question's share a quarter among its lanes. Of the ceiling alone, the sixteen lanes of four questions went past it by
    /// half.
    /// </summary>
    private long MostOfTop => Math.Min(Memory!.Ceiling / 16, Memory.Share / (4 * Math.Max(1, Lanes)));

    /// <summary>The refusal of the first groups of an order, which has the question asked again without them.</summary>
    private VortexMemoryException TopRefused(long asked)
    {
        VortexMemoryException refused = Memory!.Exceeded("group by", Keys?.Count ?? 1, asked);
        refused.OfTop = true;
        return refused;
    }

    /// <summary>
    /// Whether the lane took what the process had no room for, and holds nothing it can write aside: before it goes on, it waits
    /// for others to give some back. Never one whose groups go to a core that spills, though the core holds none now: what its
    /// next rows take goes to the scratch after them.
    /// </summary>
    private bool Stuck => _arrays is { PastProcess: true } && !Gives && _core is not { Core.Spills: true };

    /// <summary>Whether the lane may hold groups that go to the scratch, and what they lie in: the core's, or its table's, which it writes itself or through the core it turns to.</summary>
    private bool Gives => _core is { } lane ? lane.Core.CanSpill || lane.HoldsBatches : Keys is { Count: > 0 } && (CanEvict || Pressure is not null);

    /// <summary>
    /// The groups the lane holds written to the scratch: some of the core's parts, all of them for an older question that
    /// waits (<see cref="MemoryStep.ToldToGive"/>); its own table, turning to the core when it has one. False when none went.
    /// </summary>
    private async ValueTask<bool> GiveAsync(MemoryStep step, CancellationToken cancellationToken)
    {
        if (_core is { } lane)
        {
            // The batches it fills are cut from slabs that others' lie in too: a slab goes back once none is in use.
            if (step.ToldToGive || !lane.Core.CanSpill)
            {
                lane.GiveBatches();
            }

            await lane.Core.SpillAsync(step, cancellationToken, whole: step.ToldToGive || Memory!.Held <= Memory.SpillsDownTo).ConfigureAwait(false);
            lane.Core.LetIdleSlabs();
            return true;
        }

        if (!_spilling && Pressure is not null)
        {
            await TurnAsync(cancellationToken).ConfigureAwait(false);
            if (_core is not null)
            {
                return true;
            }
        }

        // A lane that keeps its table beside a core may turn to it yet: it writes no run, which the core would not deliver.
        if (!CanEvict || Pressure is { Core: not null } || Keys!.Count == 0)
        {
            return false;
        }

        _spilling = true;
        await EvictAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    // What the growths of the tables of the account the partition let go of, turning to the core, cost.
    private long _handed;
    private long _handedBytes;
    private long _copiedBytes;

    /// <summary>The rows the partition folded.</summary>
    internal long RowsFolded => _rowsFolded;

    /// <summary>What its tables' growths cost: the arrays its accounts handed out, their bytes, and the bytes copied from an array into the one that replaced it.</summary>
    internal (long Arrays, long Bytes, long Copied) Growth =>
        (_handed + (_arrays?.Handed ?? 0), _handedBytes + (_arrays?.HandedBytes ?? 0), _copiedBytes + (_arrays?.CopiedBytes ?? 0));

    /// <summary>The bytes the partition reserved in the query's memory for the arrays its account does not hand out, read once a batch.</summary>
    internal long Accounted { get; private set; }

    /// <summary>The bytes of those arrays at the last reading, which the query's memory measures.</summary>
    internal long Measured { get; private set; }

    /// <summary>What the partition's groups hold past the arrays its account handed out and counted as they came.</summary>
    private long OutsideAccount => Math.Max(0, Footprint - (_arrays?.Out ?? 0));

    internal GroupKeys? Keys { get; private set; }

    /// <summary>
    /// The bytes the partition's groups hold, at the capacity of their arrays: the keys' index, the
    /// records, and what each slot holds apart from them.
    /// </summary>
    internal long Footprint => (Keys?.Footprint ?? 0) + (_componentKeys?.Footprint ?? 0) + AggregateSlot.FootprintOf(Slots);

    /// <summary>
    /// Room for the group of each of <paramref name="rows"/> rows, the one held before given back: rented
    /// from the pool a power of two long, cleared, as a new array starts, since a row a
    /// selection leaves out keeps what the array held, and another query's groups would be past this
    /// one's. The shared array pool kept an array for each thread that gave one back, which the lane of
    /// the next query, on another thread, did not find: half a megabyte a query at fourteen lanes.
    /// </summary>
    private void RentRowGroups(int rows)
    {
        GiveBackRowGroups();
        _rowGroups = ScratchBlock<int>.Rent((int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(rows, 16)));
    }

    /// <summary>The groups of the rows given back to the pool, once nothing folds into the partition.</summary>
    private void GiveBackRowGroups() => Scratch.Return(ref _rowGroups);

    /// <summary>
    /// Drops the partition's groups, its keys, states and scratch, once another holds them: a lane's
    /// tables die with the merge, whatever still holds the partition. Frames of the pass do: a
    /// blocking group by goes out in continuations of the lane or the merge worker that finished
    /// last, on its stack, and the compiler clears an async method's hoisted locals as their scope
    /// ends, never its parameters (the partitions of <c>MergeAsync</c>, <c>RunQueueAsync</c> and
    /// <c>RunPartitionAsync</c>) nor what a lane's closure captured.
    /// </summary>
    internal void Release()
    {
        ReturnArrays();
        Keys = null;
        Slots = [];
        Records = null;
        GiveBackRowGroups();
        LetFiltersGo();

        // The scratch of the folds, back to the pool, which the next query's lanes take theirs from:
        // dropped, each lane of a top on 32 lanes allocated its narrowed selection anew.
        Scratch.Return(ref _narrowed);
        Scratch.Return(ref _keptRows);
        Scratch.Return(ref _gatheredFrom);
        Scratch.Return(ref _componentOf);
        Scratch.Return(ref _componentRows);
        Scratch.Return(ref _followMap);
        Scratch.Return(ref _followComponents);
        _ranges.Release();
        _componentRanges.Release();
    }

    /// <summary>
    /// The partition's tables, a result, delivered: their arrays back to the pool for the next query,
    /// which grew its own again while a collection took these; its query gave its memory back whole,
    /// so its account counts them nowhere.
    /// </summary>
    internal void Delivered()
    {
        _arrays?.Forget();
        Release();
    }

    /// <summary>
    /// Lets the partition's tables go and gives back what it held of its query's memory: a range a
    /// stream followed into the partition before it, whose groups now live there.
    /// </summary>
    internal void LetGo()
    {
        ReturnArrays();
        GiveBack();
        Release();
    }

    /// <summary>
    /// The arrays of the partition's keys and records back to the account they came from, a lane's, which
    /// keeps a few small ones as spares and gives the rest back to the pool, for the next table of their
    /// class, this query's or the next one's: a lane's tables were left to the next collection, every
    /// query growing its own again. Before what the partition held of its query's memory is given back,
    /// the account counting each out; its tables are empty after.
    /// </summary>
    private void ReturnArrays()
    {
        Keys?.Release();
        Records?.Release();

        // The arrays of the slots that keep states of their own: texts' pages, distinct pairs. Left to
        // the collector, every query took them new, 120 MB a text minimum over a million groups.
        foreach (AggregateSlot slot in Slots)
        {
            slot.Release();
        }

        // The lane's side of the core, its applier and the partition it bypassed its cache with, and an
        // account of the partition's own, which gives back to the query what it kept reserved; a lane's
        // keeps nothing.
        _core?.Release();
        _arrays?.Clear();
    }

    /// <summary>
    /// The arrays of the lane's keys, records and slots back to the pool in the middle of the pass, its groups written to the
    /// scratch or held by another, for the tables made after them: but for the settled slots, which every lane shares.
    /// </summary>
    /// <remarks>
    /// Their bytes alone given back, the arrays went to the collector: 32 group bys by texts under 1 GiB made 4 GiB of them
    /// again, each a table that had just been let go.
    /// </remarks>
    private void ReturnTables()
    {
        Keys?.Release();
        Records?.Release();
        for (int i = 0; i < Slots.Length; i++)
        {
            if (!ReferenceEquals(Slots[i], _settledSlots[i]))
            {
                Slots[i].Release();
            }
        }
    }

    /// <summary>What the partition's tables held of its query's memory given back: their arrays returned first (<see cref="ReturnTables"/>), or left to the next collection.</summary>
    private void GiveBack()
    {
        if (Memory is { } memory)
        {
            memory.Shrink(Accounted);
            memory.Measure(-Measured);
            _arrays?.LetGo();
            Accounted = 0;
            Measured = 0;
        }
    }

    /// <summary>
    /// The cache of a lane of a lean core, from its first batch: its arrays reserved each alone, nothing
    /// ahead, and taken past the budget when they must, as a lane turned to the core reserves its cache.
    /// Bounded by the core's capacity, the caches are the least the query holds; a quarter
    /// of a megabyte ahead on every lane outweighed the budget of a small <c>Distinct</c>, which failed
    /// where its core would spill.
    /// </summary>
    internal void ReserveExactly()
    {
        if (_arrays is { } arrays)
        {
            arrays.Overdraws = true;
            arrays.Exact = true;
        }
    }

    /// <summary>
    /// The lane turned to <paramref name="core"/> (<see cref="TurnTo"/>), by <paramref name="step"/>, its own or that of the
    /// lane that turns it. What emptying its table takes is held before it starts, where it would be taken past the budget;
    /// once nothing goes on that would make that room, the table goes to the scratch instead, or past the ceiling.
    /// </summary>
    private async ValueTask EmptyIntoAsync(GroupCore core, MemoryStep? step, CancellationToken cancellationToken)
    {
        long emptied = core.EmptyingBytes(Keys!.Count);
        if (step is not null && !await step.RoomAsync(emptied, cancellationToken, gives: core.Spills ? TableBytes : 0).ConfigureAwait(false))
        {
            if (core.Spills)
            {
                await core.WriteLaneAsync(this, core.Lane(), step, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _ = await step.HoldAsync(emptied, cancellationToken).ConfigureAwait(false);
            }
        }

        TurnTo(core, step);
    }

    /// <summary>
    /// The lane turning to <paramref name="core"/>: its table,
    /// which its budget could not let grow once more, emptied into the core's batches, then let go with
    /// what it held; the lane goes on with a cache of the core's size, which takes the null group, the
    /// one group no batch carries.
    /// </summary>
    /// <param name="core">The core.</param>
    /// <param name="step">The lane that empties the table, its own or another's, whose memory held ahead its batches draw on; null outside a pass.</param>
    private void TurnTo(GroupCore core, MemoryStep? step)
    {
        if (_runs is not null)
        {
            // The merge of its runs would answer alone, without what the core holds.
            throw new UnreachableException("A lane that wrote its groups to runs does not turn to the core.");
        }

        // Emptying the table takes memory before the table can be given back: the lane's batches take it
        // past the budget meanwhile, and the lane's deposits burst nothing. Its cache takes what it needs
        // past the budget too, whenever it must: bounded by the core's capacity, it is the least the
        // query holds once it turned.
        LaneCore lane = core.Lane();
        lane.Step = step;
        _core = lane;
        core.TurnedAfter(_rowsFolded);
        lane.Pressed = true;
        lane.Turning = true;
        lane.Empty(this);

        // Its table given back before the cache is made, but for one that still holds the null group, which the cache takes.
        bool given = Keys!.Count == 0;
        if (given)
        {
            ReturnArrays();
            GiveBack();
        }

        AggregationPartition cache = core.Cache(Memory);
        if (cache._arrays is { } arrays)
        {
            arrays.Overdraws = true;
            arrays.Exact = true;
            arrays.Step = step;
        }
        if (!given)
        {
            int[]? numbers = null;
            cache.MergeFrom(this, ref numbers);
            ReturnArrays();
            GiveBack();
        }

        lane.Turning = false;
        Keys = cache.Keys;
        Slots = cache.Slots;
        Records = cache.Records;
        (_handed, _handedBytes, _copiedBytes) = Growth;
        _arrays = cache._arrays;
        _arrays?.Step = Step;
        lane.Step = Step;
        Accounted = cache.Accounted;
        Measured = cache.Measured;
    }

    /// <summary>A lane that never turned to the core, given its side of it at the end, which empties its table into the core's batches as a cache's.</summary>
    internal void Join(GroupCore core) => _core ??= core.Lane();

    /// <summary>
    /// The lanes that did not turn to the core during the pass merged into this one, under pressure, at
    /// its end: its table emptied into the core and let go, then every part's stack applied, with no
    /// table left to give back.
    /// </summary>
    internal async ValueTask TurnAtEndAsync(GroupCore core, CancellationToken cancellationToken)
    {
        if (_core is null && Keys is { Count: > 0 })
        {
            using (MemoryStep? step = Memory?.Step())
            {
                await EmptyIntoAsync(core, step, cancellationToken).ConfigureAwait(false);
            }

            _core!.Step = null;
            _arrays?.Step = null;
            core.Pressure?.Settle();
            await core.ApplyAllAsync(_core!, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>What the core tells of each group it makes, a <c>Distinct</c>'s reader; null for none.</summary>
    internal CoreEmitter? Emitter => _plan.Emitter;

    /// <summary>
    /// Whether the lane turns to the core before its next batch: its budget could not
    /// let its table grow once more, or another lane turned.
    /// </summary>
    internal bool MustTurn(int rows)
    {
        _coming = Math.Min(rows, LeastPartOfBatch);
        return _core is null && Pressure is { } pressure && (pressure.Turned || Pressed());
    }

    // The rows the lane folds next at the least, a part of its batch or all of it: as many new groups at most.
    private int _coming;

    /// <summary>
    /// The lane turning to the core, those whose table holds more than the core would cost them, one at a
    /// time when the table takes memory to empty: the others wait for their turn on a task, folding
    /// nothing. One the core cannot take, or that holds too little, keeps its table; one that took past
    /// its budget and cannot turn fails here, between two batches.
    /// </summary>
    internal async ValueTask TurnAsync(CancellationToken cancellationToken)
    {
        // A lane whose table holds less than the core would cost it keeps its table, but for one already
        // past its budget when the core spills, which a lane's table cannot; and but when a lane turned
        // on what its rows showed, where every lane turns while its table is small.
        DropUnmet();
        CorePressure pressure = Pressure!;

        // The core cannot hold the query's groups: what the lane's rows show changes nothing, and its
        // table goes to the scratch once the budget holds it no more, the lane going on with an empty one.
        if (pressure.Core is null && CanEvict)
        {
            _stayed = true;
            _spilling = true;
            if (!MemoryPressed() || Memory!.OthersShare(Pressing()))
            {
                // What other questions hold comes back in the line, which the lane joins before its next rows: the first to
                // begin has it from the last, whose groups go to the scratch instead of its own.
                return;
            }

            // A table numbered by value takes the pages of its span as its values come, whatever the
            // budget: one that holds no group yet is hashed from now on, as each run's next is.
            if (!_hashed && Keys!.Count == 0)
            {
                GroupKeys numbered = Keys;
                Keys = numbered.ForSpill(_arrays);
                numbered.Release();
                _hashed = true;
            }

            await RelieveAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (pressure.Core is not { } core || (_turnAt is null && !pressure.Outgrown && _arrays!.Out < core.LaneBytes && !(core.Spills && _arrays.Overdrawn)))
        {
            // Past its own budget, it goes on as the first of the line does; past what the process has, no further.
            if (_arrays is { PastProcess: true })
            {
                throw Memory!.Exceeded("group by", Keys?.Count ?? 1, _arrays.Out);
            }

            _arrays?.Relieved();
            _stayed = true;
            Gave();
            await LeaveAsync(pressure.Core, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_arrays!.Out < QueryMemory.Chunk && Step?.Holds(core.EmptyingBytes(Keys!.Count)) != false)
        {
            TurnTo(core, Step);
        }
        else
        {
            Task turn = pressure.EnterAsync(cancellationToken);
            using (MemoryStep.Behind(Step, turn))
            {
                await turn.ConfigureAwait(false);
            }
            try
            {
                await EmptyIntoAsync(core, Step, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                pressure.Exit();
            }
        }

        Gave();
        await LeaveAsync(core, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A lane on the core whose rows the core could not take yet: it waits for the next table given back, or spills a part.</summary>
    internal async ValueTask RoomAsync(CancellationToken cancellationToken)
    {
        LaneCore lane = _core!;
        lane.Starved = false;

        // A table still to come back is waited for; with none left, parts go to the
        // scratch. Otherwise the stack waits on its part, applied at a later burst or at the end.
        if (Pressure is { } pressure && pressure.Running > 0)
        {
            Task turn = pressure.RoomAsync(cancellationToken);
            using (MemoryStep.Behind(Step, turn))
            {
                await turn.ConfigureAwait(false);
            }
        }
        else if (lane.Core.CanSpill)
        {
            await lane.Core.SpillAsync(Step, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The lane ran out of rows. Under pressure, once the core is made, one that did not turn merges its
    /// table with those of the lanes that ran out before it, in series into the largest, each let go
    /// once merged: they give back memory now, not at the pass's end, to the lanes that still run.
    /// </summary>
    /// <remarks>
    /// The groups of its rows go back first. Once it is told ended, another lane may merge it and let it go, whatever
    /// this one does: given back after, they went back twice now and then, and the pool lent them to two lanes at once.
    /// </remarks>
    internal async ValueTask EndedAsync(CancellationToken cancellationToken)
    {
        FoldsNoMore();
        if (Pressure is not { } pressure || _core is not null)
        {
            return;
        }

        Volatile.Write(ref _ended, true);
        _plan.WatchEnd?.Invoke(this);
        GroupCore? core = pressure.Turned ? pressure.Core : null;
        if (core is not null)
        {
            Task turn = pressure.EnterAsync(cancellationToken);
            using (MemoryStep.Behind(Step, turn))
            {
                await turn.ConfigureAwait(false);
            }
            try
            {
                AggregationEngine.MergeUnturned(pressure.Lanes, ended: true);
            }
            finally
            {
                pressure.Exit();
            }
        }

        await LeaveAsync(core, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The lane leaves the lanes that run with a table they may give back, once. The last to leave, once
    /// the core is made, empties the table the lanes that ran out of rows merged into: no table is left
    /// that the stacks waiting for room would wait for.
    /// </summary>
    private async ValueTask LeaveAsync(GroupCore? core, CancellationToken cancellationToken)
    {
        if (_left)
        {
            return;
        }

        _left = true;
        CorePressure pressure = Pressure!;
        if (pressure.Leave() == 0 && core is not null)
        {
            Task turn = pressure.EnterAsync(cancellationToken);
            using (MemoryStep.Behind(Step, turn))
            {
                await turn.ConfigureAwait(false);
            }
            try
            {
                if (AggregationEngine.MergeUnturned(pressure.Lanes, ended: true) is { } largest)
                {
                    await largest.EmptyIntoAsync(core, Step, cancellationToken).ConfigureAwait(false);
                    largest.Gave();
                }
            }
            finally
            {
                pressure.Exit();
            }
        }
    }

    /// <summary>The lane's table given back to its pressure's count, once: emptied into the core, merged into another, or too small to count.</summary>
    internal void Gave()
    {
        if (Pressure is { } pressure && !_given)
        {
            _given = true;
            pressure.GaveBack();
        }
    }

    /// <summary>The lanes the pass reads by, one more of which the partition's may start between two batches; null for a pass on one lane.</summary>
    internal Execution.GrowingLanes? Crew { get; set; }

    /// <summary>No lane reads for the partition, not yet at least: out of those that run, and of those whose table is to come back.</summary>
    internal void Unread()
    {
        _left = true;
        _given = true;
        Pressure?.Without();
    }

    /// <summary>A lane reads for the partition from now on, which none did (<see cref="Unread"/>).</summary>
    internal void Joins()
    {
        _left = false;
        _given = false;
        Pressure?.With();
    }

    /// <summary>Whether the lane ran out of rows without turning to the core, under pressure: any lane may merge it from then on.</summary>
    internal bool HasEnded => Volatile.Read(ref _ended);

    /// <summary>Whether the partition holds the groups of a batch's rows: never once it <see cref="HasEnded"/>.</summary>
    internal bool HoldsRowGroups => _rowGroups.Length > 0;

    // Whether the lane kept its table when it was to turn, the core unable to hold the query or its table
    // too small to repay emptying it.
    private bool _stayed;

    // Whether the lane left the lanes that run with a table they may give back, gave its table back to
    // the count, and ran out of rows.
    private bool _left;
    private bool _given;
    private bool _ended;

    /// <summary>
    /// Whether the lane's budget could not let its table grow once more: its arrays doubled, the entries
    /// the table would empty into, and a megabyte past them, on every lane that still grows one, asked
    /// without reserving; or an array it took past the budget in the batch before; or the plan's batch to
    /// turn at, in the tests. The table keeps everything its budget lets it hold: the lanes' tables stay
    /// the way the query runs while they fit.
    /// </summary>
    private bool Pressed()
    {
        if (_turnAt is int turnAt)
        {
            return _folded++ >= turnAt;
        }

        // A lane's first rows turned the query to the core: a key its first batch showed scattered over a
        // wide span (Judge), the lane turning before it folds a row; or the first rows below. Once,
        // unless the lane kept its table, the core unable to hold the query.
        if (Pressure!.Outgrown && !_stayed)
        {
            return true;
        }

        // Nearly every one of its first rows a new group, a hashed key of a million values or more: the
        // lane turns to the core while its table is a batch's, which emptying costs
        // little, where turning once the table outgrew the cache paid for it twice.
        if (TurnOnNew && !_judged && _rowsFolded >= JudgedRows)
        {
            _judged = true;
            if (Keys is { NumberedByValue: false } keys && EstimatedValues(_rowsFolded, keys.Count) >= TurnValues)
            {
                Pressure.Outgrew(CoreReason.FirstRows, _rowsFolded);
                return true;
            }

            _windowStart = _rowsFolded;
            _windowGroups = Keys?.Count ?? 0;
            _rateNewest = _rowsFolded > 0 ? (double)_windowGroups / _rowsFolded : 0;
            _windows = 1;
        }

        if (_judged && !_projected && _rowsFolded - _windowStart >= JudgedRows && Projects())
        {
            Pressure.Outgrew(CoreReason.Projection, _rowsFolded);
            return true;
        }

        return MemoryPressed();
    }

    // The projection past the first rows (Projects): where the window of rows it counts began, the groups then,
    // the rate of new groups of the last three windows, newest first, the windows counted, and whether the
    // lane judged it for good.
    private long _windowStart;
    private int _windowGroups;
    private double _rateNewest;
    private double _rateBefore;
    private double _rateOldest;
    private int _windows;
    private bool _projected;

    /// <summary>
    /// Whether the lane's groups at the end, projected from the rate of its new groups, take the query to the
    /// core: counted window after window of <see cref="JudgedRows"/> rows, never row by row. A key drawn from a
    /// fixed set of values brings new groups at a falling rate, e^(−r/K), which the uniform model of its
    /// first rows already judged (<see cref="EstimatedValues"/>); a key of sessions, a few rows each, at a rate
    /// that does not fall, which that model takes for a few tens of thousands of values (65 536 rows, 32 768
    /// groups: 4·10⁴). Past three windows, a rate that has kept four fifths of itself over two windows makes
    /// the groups held plus the rate times the rows left; past <see cref="TurnValues"/>, with rows left to repay
    /// emptying the table, twice its groups, the lane turns, once. A key in the order of the rows, every batch
    /// new groups the core takes no better, never turns (<see cref="GroupKeys.Ascending"/>).
    /// </summary>
    private bool Projects()
    {
        GroupKeys? keys = Keys;
        if (keys is not { NumberedByValue: false } || ExpectedRows <= 0)
        {
            _projected = true;
            return false;
        }

        long rows = _rowsFolded - _windowStart;
        int added = keys.Count - _windowGroups;
        _rateOldest = _rateBefore;
        _rateBefore = _rateNewest;
        _rateNewest = (double)added / rows;
        _windowStart = _rowsFolded;
        _windowGroups = keys.Count;
        if (++_windows < 3)
        {
            return false;
        }

        // A falling rate is a key of fixed values, which the first rows judged: the lane projects no more.
        if (_rateNewest < 0.8 * _rateOldest)
        {
            _projected = true;
            return false;
        }

        long left = ExpectedRows - _rowsFolded;
        if (keys.Count + (_rateNewest * left) < TurnValues || left < 2L * keys.Count)
        {
            return false;
        }

        _projected = true;
        return !keys.Ascending(keys.Count - added, keys.Count);
    }

    /// <summary>
    /// Whether the budget holds the lane's table no more: an array it took past the budget in the batch
    /// before, or a doubling and the entries its table empties into the core, on every lane that still
    /// grows one, that the budget would not grant. The lanes grow together, and each one's doubling past
    /// the budget would come at once. A lane whose table spills empties it into its scratch a page at a
    /// time instead, and asks only when its next batch may make its table grow: a table at its size for
    /// good would otherwise go to the scratch under a budget that holds it twice. Never a table that weighs little
    /// (<see cref="WeighsLittle"/>), under a budget others fill.
    /// </summary>
    private bool MemoryPressed()
    {
        if (_spilling && Memory is not null && WeighsLittle)
        {
            return false;
        }

        if (_arrays is { Overdrawn: true })
        {
            return true;
        }

        if (Memory is not { } memory)
        {
            return false;
        }

        return Pressing() is > 0 and long pressing && !memory.CanGrow(pressing);
    }

    /// <summary>What the lanes that still grow a table ask the budget for before their next batch (<see cref="MemoryPressed"/>); 0 for nothing.</summary>
    private long Pressing()
    {
        int running = Math.Max(1, Pressure?.Running ?? 1);
        if (!_spilling)
        {
            return ((2 * _arrays!.Out) + QueryMemory.Chunk) * running;
        }

        long growth = GrowthFor(_coming);
        return growth > 0 ? (growth + SpillBuffer.PageOf(Memory, Lanes)) * running : 0;
    }

    /// <summary>
    /// The bytes the table would take more merging <paramref name="lane"/>'s, <paramref name="groups"/> of
    /// its groups new here: the table the retired lanes share, before it takes a lane's.
    /// </summary>
    internal long GrowthFor(AggregationPartition lane, int groups)
    {
        long bytes = (Keys?.GrowthFor(groups) ?? 0) + (Records?.GrowthFor(groups) ?? 0);
        for (int i = 0; i < Slots.Length; i++)
        {
            bytes += _inputs[i] == Settled ? 0 : Slots[i].GrowthFor(lane.Slots[i], groups);
        }

        return bytes;
    }

    /// <summary>The bytes the lane's table would take more were <paramref name="rows"/> rows to come, as many new groups and values at most.</summary>
    internal long GrowthFor(int rows)
    {
        long bytes = (Keys?.GrowthFor(rows) ?? 0) + (Records?.GrowthFor(rows) ?? 0);
        foreach (AggregateSlot slot in Slots)
        {
            bytes += slot.GrowthFor(rows);
        }

        return bytes;
    }

    /// <summary>A slot for each aggregate of the plan: the settled one, or a new one.</summary>
    internal static AggregateSlot[] NewSlots(AggregationPlan plan, AggregateSlot?[] settled, ScanSource? source) =>
        NewSlots(plan, settled, source, out _);

    /// <summary>
    /// The arrays of slots <see cref="NewSlots(AggregationPlan, AggregateSlot?[], ScanSource?, out GroupRecords?, TableArrays?, RecordLayout?)"/>
    /// made on an account, back to it: the records they share, once, and what each keeps of its own.
    /// </summary>
    internal static void ReleaseSlots(AggregateSlot[] slots)
    {
        GroupRecords? released = null;
        foreach (AggregateSlot slot in slots)
        {
            if (slot.Bound is { } records && !ReferenceEquals(records, released))
            {
                records.Release();
                released = records;
            }

            slot.Release();
        }
    }

    /// <summary>
    /// A slot for each aggregate of the plan, the settled one or a new one, the new ones whose states
    /// hold no reference sharing <paramref name="records"/>, a record a group, laid out as
    /// <paramref name="layout"/> says when the caller knows it already: a core's, the same for each of
    /// its sub-tables, whose four objects each made again.
    /// </summary>
    internal static AggregateSlot[] NewSlots(
        AggregationPlan plan, AggregateSlot?[] settled, ScanSource? source, out GroupRecords? records, TableArrays? account = null, RecordLayout? layout = null)
    {
        AggregateSlot[] slots = new AggregateSlot[settled.Length];
        for (int i = 0; i < settled.Length; i++)
        {
            if (settled[i] is { } answer)
            {
                slots[i] = answer;
                continue;
            }

            slots[i] = plan.Aggregates[i].Create(source, plan.MeanRead[i]);
            if (account is not null)
            {
                slots[i].Govern(account);
            }
        }

        records = null;
        if ((layout ?? RecordLayout.Of(slots)) is { } laid)
        {
            records = new GroupRecords(laid, account);
            for (int i = 0; i < slots.Length; i++)
            {
                if (laid.Offsets[i] >= 0)
                {
                    slots[i].Bind(records, laid.Offsets[i]);
                }
            }
        }

        return slots;
    }

    /// <summary>The time the partition's passes took, in <see cref="Stopwatch"/> ticks: the lane's active time.</summary>
    internal long ActiveTicks { get; set; }

    /// <summary>The ranges of rows the partition read.</summary>
    internal int Ranges { get; set; }

    /// <summary>The partition's groups when its last pass ended, before any merge.</summary>
    internal int GroupsAtEnd { get; set; }

    /// <summary>
    /// The group of the last row read whose key is not null, or -1: the group a key that streams
    /// keeps open; on a composite key, the group of the streaming component's value. Read
    /// <see cref="Backward"/>, the group of the batch's first such row, its smallest key.
    /// </summary>
    internal int LastValueGroup { get; private set; } = -1;

    /// <summary>
    /// Whether the batches come last one first, each in file order, on a key sorted ascending: the
    /// group a batch leaves open is then that of its first row, whose key the batches before it in
    /// the file may still hold.
    /// </summary>
    internal bool Backward { get; init; }

    /// <summary>The value of the streaming component a group holds, as the number <see cref="LastValueGroup"/> is: the group itself on a key of one column.</summary>
    internal int ComponentOf(int group) => _componentKeys is null ? group : _componentOf[group];

    /// <summary>Appends the value of the streaming component the open groups hold to <paramref name="store"/>.</summary>
    internal void AppendOpen(Writing.ColumnStore store) => (_componentKeys ?? Keys!).Append(0, store, [LastValueGroup]);

    /// <summary>The number of the streaming component's null, or -1.</summary>
    internal int ComponentNull => (_componentKeys ?? Keys!).NullNumber;

    /// <summary>
    /// Keeps the groups <paramref name="groups"/> alone, keys and states, numbered again from 0 in
    /// their order, the indexes keeping their size: a top's best groups.
    /// </summary>
    internal void Keep(ReadOnlySpan<int> groups) => Keep(groups, carry: false);

    /// <summary>
    /// <see cref="Keep(ReadOnlySpan{int})"/> for a stream once it has delivered the groups it closed, the
    /// indexes making room for as many groups as those brought (<see cref="GroupKeys.Carry"/>).
    /// </summary>
    internal void Carry(ReadOnlySpan<int> groups) => Keep(groups, carry: true);

    private void Keep(ReadOnlySpan<int> groups, bool carry)
    {
        if (_componentKeys is not null)
        {
            // The values of the component the kept groups hold, kept too and numbered again.
            Span<int> components = stackalloc int[2];
            int count = 0;
            foreach (int group in groups)
            {
                int component = _componentOf[group];
                if (components[..count].IndexOf(component) < 0)
                {
                    if (count == components.Length)
                    {
                        throw new InvalidOperationException("A streaming group by keeps the groups of one value of its component and of its null.");
                    }

                    components[count++] = component;
                }
            }

            components[..count].Sort();
            if (carry)
            {
                _componentKeys.Carry(components[..count]);
            }
            else
            {
                _componentKeys.Keep(components[..count]);
            }
            for (int i = 0; i < groups.Length; i++)
            {
                _componentOf[i] = components[..count].IndexOf(_componentOf[groups[i]]);
            }

            LastValueGroup = components[..count].IndexOf(LastValueGroup);
        }
        else
        {
            LastValueGroup = groups.IndexOf(LastValueGroup);
        }

        // The first and the last group of a range are kept, all of them: their new numbers ascend as their old ones did.
        for (int i = 0; i < _edges.Count; i++)
        {
            _edges[i] = groups.BinarySearch(_edges[i]);
        }

        // Of the one value a stream keeps and the null, neither comes before the other.
        Front = -1;

        if (carry)
        {
            Keys!.Carry(groups);
        }
        else
        {
            Keys!.Keep(groups);
        }

        Records?.Keep(groups);
        foreach (AggregateSlot slot in Slots)
        {
            slot.Keep(groups);
        }
    }

    /// <summary>
    /// Hands the partition the blocks the zone maps settled within <paramref name="rows"/>, its
    /// own: each is folded when the rows before it are, before the batch after it, or at the end.
    /// </summary>
    internal void Settle(ZoneSettling settling, RowRange rows)
    {
        _settling = settling;
        (_settledNext, _settledEnd) = settling.Within(rows);
    }

    /// <summary>The first groups of an order on the key the query takes, which the partition keeps alone as it goes; null to keep every group.</summary>
    internal KeyTop? Top
    {
        get => _top;
        init
        {
            _top = value;
            _opening = value is { Closed: true };
        }
    }

    private readonly KeyTop? _top;

    // On a top of closed groups: whether the range the partition reads has met no value yet, whose first group is then one a
    // range before may hold rows of; the first and the last group of each range it met, ascending; those and the ones open
    // at the last batch's end (OpenGroups); and the rows folded when it last judged its groups.
    private bool _opening;
    private readonly List<int> _edges = [];
    private readonly List<int> _open = [];
    private long _judgedAt;

    /// <summary>The rows folded since a top of closed groups last judged them.</summary>
    internal long RowsSinceTrim => _rowsFolded - _judgedAt;

    /// <summary>The groups a top of closed groups judged and kept, the first ones: those from there on it has not judged.</summary>
    internal int JudgedGroups { get; private set; }

    /// <summary>
    /// Keeps the groups <paramref name="kept"/> alone, ascending, which a top of closed groups judged, and the open ones. The
    /// one the last batch ended in is judged once it closes: the last numbered, unless a range began or ended in it.
    /// </summary>
    internal void Judged(ReadOnlySpan<int> kept)
    {
        Keep(kept, carry: true);
        JudgedGroups = LastValueGroup < 0 || _edges.BinarySearch(LastValueGroup) >= 0 ? kept.Length : LastValueGroup;
        _judgedAt = _rowsFolded;
    }

    /// <summary>
    /// The groups of a sorted key whose rows other ranges may hold, or the next batch, ascending: the first and the last of
    /// each range read, the one the last batch ended in, and the null.
    /// </summary>
    internal ReadOnlySpan<int> OpenGroups()
    {
        _open.Clear();
        _open.AddRange(_edges);
        Mark(_open, LastValueGroup);
        Mark(_open, Keys!.NullNumber);
        return System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_open);
    }

    /// <summary>Puts <paramref name="group"/> in its place among <paramref name="groups"/>, ascending, when it is a group and is not there yet.</summary>
    private static void Mark(List<int> groups, int group)
    {
        int at = group < 0 ? 0 : groups.BinarySearch(group);
        if (at < 0)
        {
            groups.Insert(~at, group);
        }
    }

    /// <summary>
    /// Whether a key numbered by value may number its span whole (<see cref="GroupKeys.NumberWhole"/>): a
    /// lane of a group by's pass, whose groups no one reads before its rows are folded but through
    /// <see cref="DropUnmet"/>; never with a top, the core or a key that streams.
    /// </summary>
    internal bool NumbersWhole { get; init; }

    // Whether the partition judged at its first batch whether its key numbers its span whole.
    private bool _wholeJudged;

    /// <summary>
    /// The rows the partition folds with the other lanes', every one of the source's, when no filter leaves any out and it may
    /// number whole a span past the private cache (<see cref="NumberDense"/>); -1 for never.
    /// </summary>
    internal long DenseRows { get; init; } = -1;

    // Whether the partition judged whether its key's span is dense enough to be numbered whole.
    private bool _denseJudged;

    /// <summary>Whether the first rows had the partition number whole a span past the private cache.</summary>
    internal bool NumberedDense { get; private set; }

    /// <summary>
    /// The share of its key's span, one row in so many values, a lane alone judges its density by, <see cref="JudgedRows"/>
    /// rows at least: were every value it will ever meet among them, the states of the span would be sixteen times theirs.
    /// </summary>
    private const int DenseJudgedShare = 16;

    /// <summary>
    /// The share of a span its rows must be expected to meet for it to be numbered whole: what as many uniform rows as
    /// values meet, 63 %, and a little less, so that the states of the values never met stay fewer than the others'.
    /// </summary>
    private const double MetShare = 0.6;

    /// <summary>
    /// The groups a row the lanes' spans numbered whole may hold among them: past it, going over every lane's span to merge
    /// them outweighs the rows each lane folds, and their tables, a span a lane, what the lanes would hold of their own rows.
    /// </summary>
    private const int DenseGroupsPerRow = 4;

    /// <summary>
    /// Numbers whole the span of a key numbered by value, once the first rows say that most of its values will be met: past
    /// the private cache, a row otherwise misses it twice, for its number in the table of groups and for its record, and the
    /// tables of keys and states double as groups come, each time copied. Judged on the values the rows met, not on the span
    /// and the rows alone: ten thousand identifiers spread over ten million values would take the states of ten million.
    /// </summary>
    /// <remarks>
    /// Only where <see cref="GroupKeys.NumberWhole"/> could: the groups' states in their records, no top, core nor component. Every row
    /// is to be folded, so that the values met by the first rows foretell those met by all. And the query's memory could
    /// grant the tables of every lane three times: a lane turns to the core when twice what it holds is refused, which
    /// these, made at their full length, must not bring closer. Lanes that did so are merged number by number
    /// (<see cref="AggregationEngine.MergeSpansAsync"/>).
    /// </remarks>
    private void NumberDense()
    {
        if (DenseRows < 0 || Top is not null || _core is not null || _componentKeys is not null || RecordBytes() is not (>= 0 and long bytes)
            || Keys is not { NumberedByValue: true, ValueSpan: { } known } keys || (Lanes > 1 && known.Span * (ulong)Lanes > (ulong)DenseRows * DenseGroupsPerRow))
        {
            _denseJudged = true;
            return;
        }

        if ((ulong)_rowsFolded < known.Span / DenseJudgedShare)
        {
            return;
        }

        _denseJudged = true;
        double values = Math.Min(known.Span, EstimatedValues(_rowsFolded, keys.MetGroups));
        double met = values * -double.ExpM1(-DenseRows / values);
        if (met < known.Span * MetShare)
        {
            return;
        }

        if (Memory is { } memory && !memory.CanGrow((3 * Math.Max(1, Lanes) * ((long)known.Span + 1) * (bytes + keys.EntryBytes)) + QueryMemory.Chunk))
        {
            return;
        }

        int groups = keys.Count;
        if (!keys.TryNumberDense(out Block<int> numbers))
        {
            return;
        }

        try
        {
            ReadOnlySpan<int> moved = numbers.AsSpan(0, groups);
            Records?.Renumber(moved, keys.Count);
            LastValueGroup = LastValueGroup < 0 ? -1 : moved[LastValueGroup];
            NumberedDense = true;
            foreach (AggregateSlot slot in Slots)
            {
                slot.EnsureGroups(keys.Count);
            }
        }
        finally
        {
            Buffers.Blocks.Return(numbers);
        }
    }

    /// <summary>
    /// The bytes of a group's record, or -1 when a slot keeps its states apart. The groups no row met are
    /// dropped by a keep, which moves the records within their array, but a set of values a group to
    /// arrays beside the old: a distinct count by a thousand values numbered whole, three in ten never
    /// met, held 47 MB at its peak at one lane rather than 29.
    /// </summary>
    private long RecordBytes()
    {
        for (int i = 0; i < Slots.Length; i++)
        {
            if (_inputs[i] != Settled && Slots[i].StateBytes == 0)
            {
                return -1;
            }
        }

        return (long)(Records?.Layout.Stride ?? 0) * sizeof(ulong);
    }

    /// <summary>
    /// The groups of a span numbered whole that no row met, dropped, keys and states: before anyone else
    /// reads the partition's groups, at the end of its lane, or when it turns to the core or writes its
    /// table to the scratch. Its key numbers values as they first come from then on.
    /// </summary>
    internal void DropUnmet()
    {
        if (Keys?.Met(out int count) is { IsDefault: false } met)
        {
            Keep(met.AsSpan(0, count));
            GroupsAtEnd = count;
            Buffers.Blocks.Return(met);
        }
    }

    /// <summary>
    /// Whether the partition met too few rows to judge whether its key's span is worth numbering whole, those of a lane that
    /// started late, or none, the session having had no lane left for it: its groups, no more than those rows, are all in its table.
    /// </summary>
    internal bool MetFewRows => !_denseJudged && !Evicted && Keys is { } keys && (_rowsFolded > 0 || keys.Count == 0);

    /// <summary>Whether the partition's key still numbers its span whole, the values no row met among its groups (<see cref="GroupKeys.HoldsSpan"/>).</summary>
    internal bool HoldsSpan => Keys is { HoldsSpan: true };

    /// <summary>
    /// The groups of numbers 64 × <paramref name="from"/> to 64 × <paramref name="to"/> of <paramref name="other"/>, whose key
    /// numbers the same span whole, merged into this partition's of the same numbers, <paramref name="numbers"/> holding as
    /// many: the states of a record each, which lanes that take runs apart write side by side.
    /// </summary>
    internal void MergeSpan(AggregationPartition other, int from, int to, Span<int> numbers)
    {
        ReadOnlySpan<int> met = numbers[..Keys!.TakeMet(other.Keys!, from, to, numbers)];
        MergeStates(other, met, met);
    }

    /// <summary>The groups of <paramref name="other"/> past the span both number whole, once every run of it is merged (<see cref="MergeSpan"/>).</summary>
    internal void MergePastSpan(AggregationPartition other)
    {
        Keys!.TakeRest(other.Keys!, out int[] groups, out int[] into);
        foreach (AggregateSlot slot in Slots)
        {
            slot.EnsureGroups(Keys.Count);
        }

        MergeStates(other, groups, into);
    }

    private void MergeStates(AggregationPartition other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        for (int i = 0; i < Slots.Length; i++)
        {
            if (_inputs[i] != Settled)
            {
                Slots[i].MergeFrom(other.Slots[i], from, into);
            }
        }
    }

    /// <summary>
    /// The lane folds no more rows: the group of each row back to the pool now, where it went
    /// back with the partition's release, which the partition a merge in series keeps as the result
    /// never has: the next query's lane made another, half a megabyte.
    /// </summary>
    internal void FoldsNoMore()
    {
        GiveBackRowGroups();
        LetFiltersGo();
    }

    // The filters a top of closed groups passes its groups through, by operator, with what they read them into: made once
    // for every judging of the lane, where each made another.
    private GroupSelection.GroupFilterRun?[] _filters = [];

    /// <summary>The lane's own run of <paramref name="filter"/>, the operator <paramref name="at"/> of <paramref name="query"/>.</summary>
    internal GroupSelection.GroupFilterRun FilterRun(AggregationQuery query, int at, GroupFilter filter)
    {
        if (_filters.Length == 0)
        {
            _filters = new GroupSelection.GroupFilterRun?[query.Operators.Length];
        }

        return _filters[at] ??= new GroupSelection.GroupFilterRun(query, filter, Memory);
    }

    private void LetFiltersGo()
    {
        foreach (GroupSelection.GroupFilterRun? run in _filters)
        {
            run?.Dispose();
        }

        _filters = [];
    }

    /// <summary>The groups the partition held at most when its top trimmed them.</summary>
    internal int PeakGroups { get; set; }

    /// <summary>Those of them the top counted among the groups its lanes held, at the end of a range before.</summary>
    internal int PeakCounted { get; set; }

    /// <summary>The worst of the groups the top kept at its last trim, which no row past it joins; -1 before.</summary>
    internal int TopFrontier { get; set; } = -1;

    /// <summary>
    /// The key a row's value must reach to join a top on a column's extreme (<see cref="ValueFrontier"/>):
    /// that of the worst value the top kept at the lane's last trim, or the tighter edge the lanes share,
    /// taken before each fold; null before either.
    /// </summary>
    internal long? TopEdge { get; set; }

    // The batch's selection less the rows past the top's frontier.
    private ScratchBlock<ulong> _narrowed;

    // The rows a filter kept of the batch folded, the nodes its columns were gathered from, and whether they are gathered: not
    // for a slot that keeps a row by its place in the source, nor for one an aggregate's own filter reads the batch for.
    private ScratchBlock<int> _keptRows;
    private ScratchBlock<int> _gatheredFrom;
    private readonly bool _gathers;

    /// <summary>Folds the settled blocks no batch came after: what the end of the rows leaves.</summary>
    internal void Finish()
    {
        FoldSettled(long.MaxValue);
        Top?.Trim(this, final: true);
        if (Top is { Closed: true })
        {
            // The range's last group stays open, and the next range's first will be.
            Mark(_edges, LastValueGroup);
            _opening = true;
        }
    }

    internal void Process(RecordBatch batch)
    {
        if (batch.CarriesStates)
        {
            ProcessStates(batch);
            return;
        }

        if (_settling is not null)
        {
            FoldSettled(batch.StartRow);
            if (_settledNext < _settledEnd && _settling.Start(_settledNext) < batch.StartRow + batch.RowCount)
            {
                throw new InvalidOperationException("A block the zone maps settled lies in a batch the scan read.");
            }
        }

        // Under the core, a lane whose cache finds too few of its keys folds its rows apart, a group
        // each.
        if (Core is { } core && core.Bypasses(batch))
        {
            return;
        }

        int before = Keys?.Count ?? 0;
        TakeSharedEdge();
        Fold(batch);
        Top?.Trim(this, final: false);
        Core?.Fold(this, batch.SelectedRows, before);
        if (Memory is { } memory)
        {
            Account(memory);
        }
    }

    /// <summary>
    /// Folds a batch of states (<see cref="RecordBatch.CarriesStates"/>), which only a pass that asked
    /// for them (<see cref="StateRequest"/>) is sent: its key columns, read through the functions the rows'
    /// are, by the names a batch of states gives them (<see cref="StateRequest.KeyField"/>), give each row
    /// its group, and each slot folds its aggregate's states, a row standing for the rows of the data it
    /// counts, to the bits those rows would have given.
    /// </summary>
    private void ProcessStates(RecordBatch batch)
    {
        int rows = batch.RowCount;
        if (rows == 0 || batch.SelectedRows == 0)
        {
            return;
        }

        if (_componentKeys is not null || _settling is not null || Top is not null || _masks is not null)
        {
            throw new InvalidOperationException("A batch of states reached a pass that streams, settles, takes a top or filters an aggregate, which asks for none.");
        }

        // The key table numbers its groups as they come: numbering them by value is judged on a first
        // batch of rows, which this pass may never see first.
        _wholeJudged = true;
        CanonicalArena arena = batch.Arena;
        int root = batch.RootIndex;
        ReadOnlySpan<ulong> selection = batch.SelectionWords;
        int before = Keys?.Count ?? 0;
        if (_rowGroups.Length < rows)
        {
            RentRowGroups(rows);
        }

        Span<int> groups = _rowGroups.AsSpan(0, rows);
        if (Keys is null)
        {
            groups.Clear();
        }
        else
        {
            for (int c = 0; c < _keyCount; c++)
            {
                // A partial's keys are as the functions gave them, under names of their places.
                FieldExpr key = batch.KeysApplied ? StateRequest.PartialField(c) : StateRequest.KeyField(_columns[c].Field);
                int node = FilterEvaluator.Resolve(arena, root, key, rows);
                while (arena.RecordRef(node).Kind == CanonicalKind.Extension)
                {
                    node = arena.GetNode(node).StorageIndex;
                }

                _nodes[c] = node;
            }

            _ranges.Clear();
            if (Keys.Assign(arena, _nodes.AsSpan(0, _keyCount), rows, selection, _rowGroups, _ranges))
            {
                for (int r = 0; r < _ranges.Count; r++)
                {
                    groups[_ranges.StartAt(r).._ranges.EndAt(r)].Fill(_ranges.GroupAt(r));
                }
            }
        }

        int count = Keys?.Count ?? 1;
        for (int i = 0; i < Slots.Length; i++)
        {
            Slots[i].EnsureGroups(count);
        }

        ReadOnlySpan<long> stood = StateColumn(arena, root, StateNames.Rows);
        long number = 0;
        for (int i = 0; i < Slots.Length; i++)
        {
            if (_inputs[i] == Settled)
            {
                continue;
            }

            if (StateRequest.FoldsValues(_plan.Aggregates[i].Kind))
            {
                // A table of sketches holds the sketch of the column's values in each row, in place of the column, which
                // an approximate count merges.
                int column = _inputs[i];
                _distinctColumns ??= new byte[]?[Slots.Length];
                byte[] sketches = _distinctColumns[i] ??= StateNames.DistinctOf(StateRequest.NameOf(_columns[column].Field));
                if (Sketched(arena, root, sketches, stood, out StateInput distinct))
                {
                    if (_plan.Aggregates[i].Kind != AggregateKind.ApproximateCountDistinct || !Slots[i].StepStates(in distinct, selection, groups))
                    {
                        throw new InvalidOperationException($"A batch of distinct sketches reached the aggregate {_plan.Aggregates[i].Kind}, which folds none.");
                    }

                    continue;
                }

                // A distinct count folds the column the states are keyed by, a value a row of states: the values the
                // rows hold, each met once or more, which a distinct count does not tell apart.
                int node = FilterEvaluator.Resolve(arena, root, StateRequest.KeyField(_columns[column].Field), rows);
                while (arena.RecordRef(node).Kind == CanonicalKind.Extension)
                {
                    node = arena.GetNode(node).StorageIndex;
                }

                _nodes[column] = node;
                _startRow = batch.StartRow;
                number = number == 0 ? ++_batch : number;
                Slots[i].StepRows(Input(number, arena, i, rows, selection), groups);
                continue;
            }

            StateNames? names = null;
            if (_plan.Aggregates[i].Input is { } measured)
            {
                _stateNames ??= new StateNames?[Slots.Length];
                names = _stateNames[i] ??= new StateNames(StateRequest.NameOf(measured.Field));
            }

            StateInput input = StatesOf(arena, root, names, stood, sketched: _plan.Aggregates[i].Kind is AggregateKind.Distribution or AggregateKind.Quantile);
            if (!Slots[i].StepStates(in input, selection, groups))
            {
                throw new InvalidOperationException($"A batch of states reached the aggregate {_plan.Aggregates[i].Kind}, which folds none.");
            }
        }

        _rowsFolded += rows;
        Core?.Fold(this, batch.SelectedRows, before);
        if (Memory is { } memory)
        {
            Account(memory);
        }
    }

    /// <summary>
    /// The group of each of the first <paramref name="rows"/> rows of the last batch of states the partition folded: what an
    /// estimate sums by stratum beside the states the partition merges.
    /// </summary>
    internal ReadOnlySpan<int> StateGroups(int rows) => _rowGroups.AsSpan(0, rows);

    /// <summary>
    /// The states of the aggregate whose measure's columns <paramref name="names"/> names in a batch of states, and with
    /// <paramref name="sketched"/>, a distribution's, its sketches; the rows alone for a count of rows.
    /// </summary>
    private static StateInput StatesOf(CanonicalArena arena, int root, StateNames? names, ReadOnlySpan<long> rows, bool sketched)
    {
        if (names is null)
        {
            return new StateInput { Rows = rows };
        }

        CanonicalNode batch = arena.GetNode(root);
        bool floats = batch.DType.IndexOfField(names.FloatSums[0]) >= 0;

        // The columns MeasureLayout.Names lists, found one at a time by their names in UTF-8, made once for the partition.
        byte[][] sum = floats ? names.FloatSums : names.IntegerSums;

        // A table of sketches holds each measure's besides its states, a binary column of them, which a distribution alone
        // looks for.
        StateInput sketches = default;
        bool sketch = sketched && Sketched(arena, root, names.Sketch, rows, out sketches);
        return new StateInput
        {
            Rows = rows,
            Values = StateColumn(arena, root, names.Values),
            Sum0 = StateColumn(arena, root, sum[0]),
            Sum1 = StateColumn(arena, root, sum[1]),
            Sum2 = floats ? StateColumn(arena, root, sum[2]) : default,
            Sum3 = floats ? StateColumn(arena, root, sum[3]) : default,
            Sum4 = floats ? StateColumn(arena, root, sum[4]) : default,
            Least = StateColumn(arena, root, names.Least),
            Greatest = StateColumn(arena, root, names.Greatest),
            Floats = floats,
            SketchViews = sketch ? sketches.SketchViews : default,
            SketchData = sketch ? sketches.SketchData : default,
        };
    }

    /// <summary>
    /// The sketches of the binary column <paramref name="name"/> of a batch of states, beside the rows each row of states
    /// stands for, when the batch holds the column.
    /// </summary>
    private static bool Sketched(CanonicalArena arena, int root, ReadOnlySpan<byte> name, ReadOnlySpan<long> rows, out StateInput sketches)
    {
        CanonicalNode batch = arena.GetNode(root);
        int field = batch.DType.IndexOfField(name);
        if (field < 0)
        {
            sketches = default;
            return false;
        }

        CanonicalNode column = arena.GetNode(EncodedForms.Canonical(arena, batch.GetFieldIndex(field)));
        if (column.Kind != CanonicalKind.VarBinView)
        {
            throw new InvalidOperationException($"The column '{System.Text.Encoding.UTF8.GetString(name)}' of a batch of states is not binary.");
        }

        sketches = new StateInput { Rows = rows, SketchViews = column.Views.Span, SketchData = column.DataBuffers };
        return true;
    }

    /// <summary>The 64-bit integers of the field <paramref name="name"/> of a batch of states.</summary>
    private static ReadOnlySpan<long> StateColumn(CanonicalArena arena, int root, ReadOnlySpan<byte> name)
    {
        CanonicalNode batch = arena.GetNode(root);
        int field = batch.DType.IndexOfField(name);
        if (field < 0)
        {
            throw new InvalidOperationException($"A batch of states holds no column '{System.Text.Encoding.UTF8.GetString(name)}'.");
        }

        CanonicalNode column = arena.GetNode(batch.GetFieldIndex(field));
        if (column.Kind != CanonicalKind.Primitive || column.PType != PType.I64)
        {
            throw new InvalidOperationException($"The column '{System.Text.Encoding.UTF8.GetString(name)}' of a batch of states is not 64-bit integers.");
        }

        return column.Values.Cast<long>();
    }

    /// <summary>
    /// The <paramref name="count"/> values <paramref name="written"/> holds, as another index wrote them
    /// <see cref="DistinctLanes.Slice"/> at a time, looked up in this partition's, the new ones added in their order.
    /// </summary>
    internal void Learn(ReadOnlySpan<byte> written, int count)
    {
        SpillReader reader = new SpillReader(written);
        ScratchBlock<int> groups = ScratchBlock<int>.Rent(Math.Min(count, DistinctLanes.Slice));
        try
        {
            for (int left = count; left > 0; left -= DistinctLanes.Slice)
            {
                Keys!.ReadKeys(ref reader, groups.AsSpan(0, Math.Min(left, DistinctLanes.Slice)));
            }
        }
        finally
        {
            Scratch.Return(ref groups);
        }

        Recount();
    }

    /// <summary>The partition takes past its budget what a merge into it needs, from now on.</summary>
    internal void TakesPast() => _arrays?.Overdraws = true;

    /// <summary>Reserves what the partition's groups grew to through a merge into it.</summary>
    internal void Recount()
    {
        if (Memory is { } memory)
        {
            Account(memory);
        }
    }

    /// <summary>
    /// Reserves <paramref name="bytes"/>, what a merge into the partition grows its tables by, before the
    /// merge starts: its arrays come out of them until <see cref="EndMerge"/>. Whether the budget
    /// granted them; true for a partition nothing counts.
    /// </summary>
    internal ValueTask<bool> ReserveAheadAsync(long bytes, MemoryStep? step, CancellationToken cancellationToken) =>
        _arrays is null ? new ValueTask<bool>(true) : _arrays.ReserveAheadAsync(bytes, step, cancellationToken);

    /// <summary>
    /// The merge <see cref="ReserveAheadAsync"/> reserved for is done: what its groups grew to outside the arrays its account hands
    /// out comes out of what was reserved, and the rest is given back. Given back whole and asked for again, that room went
    /// to the lanes that fold meanwhile, and a merge of sketches passed a budget of 4 MiB by 1.2.
    /// </summary>
    internal void EndMerge()
    {
        if (Memory is { } memory)
        {
            Account(memory, reserved: true);
        }

        _arrays?.GiveBackAhead();
    }

    /// <summary>Gives back what the partition reserved past what its groups hold: the room for a doubling, once its table grows no more.</summary>
    internal void Trim()
    {
        TrimOutside();
        _arrays?.GiveBackAhead();
    }

    /// <summary>Gives back what the partition reserved past what its groups hold outside the arrays its account hands out.</summary>
    private void TrimOutside()
    {
        long outside = Math.Max(0, OutsideAccount - AggregationEngine.LaneTables);
        if (Memory is { } memory && Accounted > outside)
        {
            memory.Shrink(Accounted - outside);
            Accounted = outside;
        }
    }

    /// <summary>
    /// Reserves twice what the partition's groups hold past the arrays its account hands out, a megabyte
    /// ahead at least, a lane's sixteenth of a smaller budget: a reading of their lengths, once a batch. Those the account hands out, it reserves
    /// as they come; the others are read here, until every
    /// table grows from an account. Twice, because a table doubles within a batch, before the next
    /// reading: its new arrays are reserved before they come, the old ones beside them only for the
    /// copy, a moment no reading sees. What the groups hold is measured too. Past
    /// the budget, the query fails, its memory given back as it unwinds.
    /// </summary>
    /// <param name="memory">The query's memory.</param>
    /// <param name="reserved">
    /// Whether a merge that reserved ahead brought them (<see cref="EndMerge"/>): they come out of that first, and once, as no
    /// batch grows the table before the next merge reserves what it grows it by.
    /// </param>
    private void Account(QueryMemory memory, bool reserved = false)
    {
        long footprint = OutsideAccount;
        if (footprint != Measured)
        {
            memory.Measure(footprint - Measured);
            Measured = footprint;
        }

        // The lane's first tables come out of the working memory it was admitted with.
        long need = ((reserved ? 1 : 2) * Math.Max(0, footprint - AggregationEngine.LaneTables)) - Accounted;
        if (reserved && need > 0)
        {
            long taken = _arrays?.TakeAhead(need) ?? 0;
            Accounted += taken;
            need -= taken;
        }

        if (need <= 0)
        {
            return;
        }

        long grow = Math.Max(need, Math.Min(QueryMemory.Chunk, memory.Ceiling / 16 / Math.Max(1, Lanes)));
        if (!memory.TryGrow(grow))
        {
            // The megabyte ahead may be what does not fit: the need alone, before failing.
            if (grow == need || !memory.TryGrow(need))
            {
                // A lane on the core folds a batch into its cache before it measures it: a batch of new
                // groups past the cache's capacity, at most, which the next flush empties. It is counted
                // past the budget, as the core then spills what it must; a lane whose table spills, as it
                // writes its table before its next batch; any lane in a pass, as it waits before its next; and a
                // merge into it, as it gives the other's table back.
                if (_arrays is not { } arrays || (_core is null && !CanEvict && Step is null && !arrays.Overdraws))
                {
                    throw memory.Exceeded("group by", Keys?.Count ?? 1, need);
                }

                arrays.Overdraw(need);
            }

            grow = need;
        }

        Accounted += grow;
    }

    /// <summary>Folds the settled blocks that start before row <paramref name="before"/>, in their order.</summary>
    private void FoldSettled(long before)
    {
        ZoneSettling? settling = _settling;
        while (settling is not null && _settledNext < _settledEnd && settling.Start(_settledNext) < before)
        {
            _settledScratch ??= settling.NewScratch(QueryMemory.AccountOf(Memory));
            TakeSharedEdge();
            Fold(settling.Batch(_settledNext++, _settledScratch));
        }
    }

    /// <summary>
    /// Narrows the next fold by the edge the lanes share where it is tighter than this lane's, before
    /// the lane's first trim too; the trim sets the lane's own again.
    /// </summary>
    /// <remarks>
    /// Taken before the fold rather than in it: there, the two nullable edges took registers from the
    /// fold's whole loop, and a group by with no top lost 5 % to them on one lane, a count by a pair of
    /// integers 7.35 to 7.78 ms.
    /// </remarks>
    private void TakeSharedEdge()
    {
        if (Top?.SharedEdge is long shared && (TopEdge is not long own || shared < own))
        {
            TopEdge = shared;
        }
    }

    private void Fold(RecordBatch batch)
    {
        int rows = batch.RowCount;
        if (rows == 0 || batch.SelectedRows == 0)
        {
            return;
        }

        long number = ++_batch;
        _startRow = batch.StartRow;
        CanonicalArena arena = batch.Arena;
        int root = batch.RootIndex;
        ReadOnlySpan<ulong> selection = batch.SelectionWords;
        for (int c = 0; c < _columns.Length; c++)
        {
            int node = FilterEvaluator.Resolve(arena, root, _columns[c].Field, rows);
            while (arena.RecordRef(node).Kind == CanonicalKind.Extension)
            {
                node = arena.GetNode(node).StorageIndex;
            }

            _nodes[c] = node;
        }

        // A row whose key lies past the worst of the top's groups is not grouped, nor folded.
        if (TopFrontier >= 0)
        {
            int words = (rows + 63) >> 6;
            Scratch.Grow(ref _narrowed, words);
            if (Keys!.Narrow(arena, _nodes.AsSpan(0, _keyCount), rows, selection, TopFrontier, Top!.Descending, _narrowed))
            {
                selection = _narrowed.AsSpan(0, words);
                if (selection.IndexOfAnyExcept(0UL) < 0)
                {
                    return;
                }
            }
        }

        // On a column's extreme, a row whose value falls short of the worst the top kept changes none
        // of its groups, nor makes one: the extreme is the query's one aggregate.
        if (TopEdge is long edge)
        {
            int words = (rows + 63) >> 6;
            Scratch.Grow(ref _narrowed, words);
            int input = _inputs[0];
            if (ValueFrontier.Narrow(arena, _nodes[input], _columns[input], rows, selection, edge, Top!.Descending, _narrowed))
            {
                selection = _narrowed.AsSpan(0, words);
                if (selection.IndexOfAnyExcept(0UL) < 0)
                {
                    return;
                }
            }
        }

        // The kernels of a batch without a selection take a vector of rows at a time, those of one with a selection a row at
        // a time: the rows kept are gathered once, for every slot to read them side by side.
        if (Keys is not null && !selection.IsEmpty && _gathers)
        {
            rows = Gathered(arena, rows, ref selection);
        }

        _masks?.Evaluate(arena, root, rows, selection);
        if (Keys is null)
        {
            for (int i = 0; i < Slots.Length; i++)
            {
                if (_inputs[i] != Settled && Folds(i))
                {
                    Slots[i].StepRange(Input(number, arena, i, rows, selection), 0, rows, 0);
                }
            }

            _rowsFolded += rows;
            if (!_slotsForetold && _rowsFolded >= JudgedRows)
            {
                ForetellSlots();
            }

            return;
        }

        if (!_slotsForetold && _rowsFolded >= JudgedRows)
        {
            ForetellSlots();
        }

        // A key numbered by value over a span whose records fit the private cache numbers it whole from
        // the first row: a row's group is its value less the least once every value is met.
        if (NumbersWhole && !_wholeJudged)
        {
            _wholeJudged = true;
            if (Top is null && _core is null && _componentKeys is null && RecordBytes() is long bytes and >= 0)
            {
                Keys.NumberWhole(bytes);
            }
        }

        // A span past that cache, which a lane alone meets nearly whole, once its first rows say so.
        if (!_denseJudged && _rowsFolded >= JudgedRows)
        {
            NumberDense();
        }

        // A question of the keys alone asks the group of no row.
        if (Slots.Length == 0 && _componentKeys is null && _streaming < 0 && Top is null && _core is null
            && Keys.TryMeet(arena, _nodes.AsSpan(0, _keyCount), rows, selection))
        {
            _rowsFolded += rows;
            if (!_foretold && _rowsFolded >= JudgedRows)
            {
                Foretell();
            }

            return;
        }

        if (_rowGroups.Length < rows)
        {
            RentRowGroups(rows);
        }

        _ranges.Clear();
        int before = Keys.Count;
        bool ranged = Keys.Assign(arena, _nodes.AsSpan(0, _keyCount), rows, selection, _rowGroups, _ranges);
        int groups = Keys.Count;
        if (ranged && _componentKeys is not null)
        {
            // The component each group holds is read row by row: a composite key's ranges spread first.
            Span<int> fill = _rowGroups.AsSpan(0, rows);
            for (int r = 0; r < _ranges.Count; r++)
            {
                fill[_ranges.StartAt(r).._ranges.EndAt(r)].Fill(_ranges.GroupAt(r));
            }
        }

        if (_opening && ValueGroup(first: true, ranged, rows, selection) is >= 0 and int opened)
        {
            Mark(_edges, opened);
            _opening = false;
        }

        LastValueGroup = _componentKeys is null
            ? LastValue(ranged, rows, selection, LastValueGroup)
            : Components(arena, rows, selection, before, groups);

        // Groups that have each seen many rows hold extremes that rarely move, which a branch predicts:
        // before, the slots fold without one.
        _rowsFolded += rows;
        _settled = _rowsFolded >= SettledRows * (long)groups;
        if (!_foretold && _rowsFolded >= JudgedRows)
        {
            Foretell();
        }

        for (int i = 0; i < Slots.Length; i++)
        {
            Slots[i].EnsureGroups(groups);
        }

        if (!ranged)
        {
            // The slots fold the batch a window at a time: the window's groups and values, and the
            // records of its groups, stay in the first level of cache from one slot to the next.
            // Records that all fit a private cache stay there whatever the slot, and the batch is
            // folded whole: a window would cost its calls for nothing.
            ReadOnlySpan<int> rowGroups = _rowGroups.AsSpan(0, rows);
            long recordBytes = Records is { } records ? (long)groups * records.Layout.Stride * sizeof(ulong) : 0;
            int window = recordBytes > WindowedBytes ? _window : rows;
            (int count, int carrier) = CountCarrier(recordBytes > CarriedBytes);
            bool fetched = recordBytes > FetchedBytes && selection.IsEmpty && Records!.Layout.Stride > FoldedWords;
            for (int start = 0; start < rows; start += window)
            {
                int end = Math.Min(rows, start + window);

                // The count rides on a fixed slot's pass when both fold the window's every row into one
                // record: a row's record reached once for both. With no slot
                // to carry it, it folds first, alone: past the cache, its short pass brings the window's
                // records in, many rows in flight, for the heavy passes after it.
                bool carried = carrier >= 0 && Folds(count)
                    && Slots[carrier].StepRowsCounted(Input(number, arena, carrier, rows, selection).Window(start, end), rowGroups, Slots[count]);
                int first = carrier < 0 && count >= 0 && Folds(count) ? count : -1;
                if (first >= 0)
                {
                    Slots[first].StepRows(Input(number, arena, first, rows, selection).Window(start, end), rowGroups);
                }
                else if (fetched)
                {
                    Records!.Fetch(rowGroups[start..end]);
                }

                // A slot and its twin, the same aggregate over another column, fold in one pass when they can.
                ulong paired = 0;
                for (int i = 0; i < Slots.Length; i++)
                {
                    if (i == first || !Folds(i) || (carried && (i == count || i == carrier)) || (i < 64 && ((paired >> i) & 1) != 0))
                    {
                        continue;
                    }

                    BatchInput input = Input(number, arena, i, rows, selection).Window(start, end);
                    int twin = TwinOf(i);
                    if (twin >= 0 && twin != first && Folds(twin) && !(carried && (twin == count || twin == carrier))
                        && Slots[i].StepRowsPaired(input, rowGroups, Slots[twin], Input(number, arena, twin, rows, selection).Window(start, end)))
                    {
                        paired |= 1UL << twin;
                        continue;
                    }

                    Slots[i].StepRows(input, rowGroups);
                }
            }

            return;
        }

        // An aggregate folds a batch's ranges in one call. Ranges this short, a key in runs of
        // seven rows, are folded row by row by an aggregate a range costs more than its rows.
        bool shortRanges = (long)_ranges.Count * ShortRange > batch.SelectedRows;
        bool filled = _componentKeys is not null;
        for (int i = 0; i < Slots.Length; i++)
        {
            if (!Folds(i))
            {
                continue;
            }

            AggregateSlot slot = Slots[i];
            BatchInput input = Input(number, arena, i, rows, selection);
            if (!shortRanges || slot.FoldsRanges(input))
            {
                slot.StepRanges(input, _ranges);
                continue;
            }

            if (!filled)
            {
                Span<int> fill = _rowGroups.AsSpan(0, rows);
                for (int r = 0; r < _ranges.Count; r++)
                {
                    fill[_ranges.StartAt(r).._ranges.EndAt(r)].Fill(_ranges.GroupAt(r));
                }

                filled = true;
            }

            slot.StepRows(input, _rowGroups.AsSpan(0, rows));
        }
    }

    /// <summary>
    /// The batch's columns over its selected rows alone, side by side; as they were when one has a form a gather
    /// would have to spread.
    /// </summary>
    /// <returns>The rows to fold: those selected, <paramref name="selection"/> then empty, or the batch's.</returns>
    private int Gathered(CanonicalArena arena, int rows, ref ReadOnlySpan<ulong> selection)
    {
        int columns = _columns.Length;
        for (int c = 0; c < columns; c++)
        {
            if (arena.RecordRef(_nodes[c]).Kind is not (CanonicalKind.Primitive or CanonicalKind.Decimal or CanonicalKind.VarBinView
                or CanonicalKind.Dictionary or CanonicalKind.Bool or CanonicalKind.Constant))
            {
                return rows;
            }
        }

        Scratch.Grow(ref _keptRows, rows);
        int kept = Compute.RowIndices.FromBits(System.Runtime.InteropServices.MemoryMarshal.AsBytes(selection), 0, default, 0, allValid: true, rows, _keptRows.AsSpan(0, rows));
        if (kept == rows)
        {
            // Every row is kept: the columns are side by side as they are.
            selection = default;
            return rows;
        }

        ReadOnlySpan<int> indices = _keptRows.AsSpan(0, kept);
        ReadOnlySpan<ulong> mask = Compute.MaskFilter.IsAccelerated && kept * 8L >= rows ? selection : default;
        Scratch.Grow(ref _gatheredFrom, columns);
        for (int c = 0; c < columns; c++)
        {
            int node = _nodes[c];
            _gatheredFrom[c] = node;
            int same = _gatheredFrom.AsSpan(0, c).IndexOf(node);
            _nodes[c] = same >= 0 ? _nodes[same] : Compute.CanonicalFilter.Apply(arena, node, indices, mask);
        }

        selection = default;
        return kept;
    }

    /// <summary>
    /// The value of the streaming component each new group holds, and the last one read that is
    /// not null: the component's own index assigns every row, and a group takes the value of the
    /// row that made it.
    /// </summary>
    private int Components(CanonicalArena arena, int rows, ReadOnlySpan<ulong> selection, int before, int groups)
    {
        GroupKeys components = _componentKeys!;
        Scratch.Grow(ref _componentRows, rows);
        _componentRanges.Clear();
        if (components.Assign(arena, _nodes.AsSpan(_streaming, 1), rows, selection, _componentRows, _componentRanges))
        {
            Span<int> rowComponents = _componentRows.AsSpan(0, rows);
            for (int r = 0; r < _componentRanges.Count; r++)
            {
                rowComponents[_componentRanges.StartAt(r).._componentRanges.EndAt(r)].Fill(_componentRanges.GroupAt(r));
            }
        }

        Scratch.GrowKeeping(ref _componentOf, groups);
        _componentOf.AsSpan(before, groups - before).Fill(-1);
        int nullComponent = components.NullNumber;
        int last = LastValueGroup;
        int first = -1;
        RowCursor cursor = new RowCursor(selection, 0, rows);
        while (cursor.Next(out int row))
        {
            int group = _rowGroups[row];
            int component = _componentRows[row];
            if (_componentOf[group] < 0)
            {
                _componentOf[group] = component;
            }

            if (component != nullComponent)
            {
                last = component;
                first = first < 0 ? component : first;
            }
        }

        int open = Backward ? first : last;
        return open < 0 || nullComponent == open ? LastValueGroup : open;
    }

    /// <summary>The group of the batch's last selected row whose key is not null, its first when read <see cref="Backward"/>; <paramref name="previous"/> when every one is null.</summary>
    private int LastValue(bool ranged, int rows, ReadOnlySpan<ulong> selection, int previous) =>
        ValueGroup(first: Backward, ranged, rows, selection) is >= 0 and int group ? group : previous;

    /// <summary>The group of the batch's <paramref name="first"/> selected row whose key is not null, or of its last; -1 when every one is null.</summary>
    private int ValueGroup(bool first, bool ranged, int rows, ReadOnlySpan<ulong> selection)
    {
        int nullGroup = Keys!.NullNumber;
        if (ranged)
        {
            for (int at = 0; at < _ranges.Count; at++)
            {
                int r = first ? at : _ranges.Count - 1 - at;
                if (_ranges.GroupAt(r) != nullGroup)
                {
                    return _ranges.GroupAt(r);
                }
            }

            return -1;
        }

        for (int at = 0; at < rows; at++)
        {
            int row = first ? at : rows - 1 - at;
            if ((selection.IsEmpty || ((selection[row >> 6] >> (row & 63)) & 1) != 0) && _rowGroups[row] != nullGroup)
            {
                return _rowGroups[row];
            }
        }

        return -1;
    }

    /// <summary>
    /// <see cref="Follow"/>, its arrays taken past the budget when it refuses them rather than the merge
    /// failing halfway; whether they were, the partition then relieved.
    /// </summary>
    /// <param name="next">The partition of the next range.</param>
    /// <param name="numbers">The numbers of the groups of a partition past those every thread shares, the caller's.</param>
    internal bool FollowPast(AggregationPartition next, ref int[]? numbers)
    {
        bool overdraws = OverdrawFrom();
        try
        {
            Follow(next, ref numbers);
        }
        finally
        {
            OverdrawTo(overdraws);
        }

        return Overdrew();
    }

    /// <summary>
    /// Folds in <paramref name="earlier"/>, the open groups of the rows before this partition's, which
    /// stands for both from then on: the few groups those rows left open where following this partition
    /// would put all of its own into them. Taken past the budget as <see cref="FollowPast"/> takes them;
    /// whether they were.
    /// </summary>
    /// <param name="earlier">The partition of the rows before.</param>
    /// <param name="numbers">The numbers of the groups of a partition past those every thread shares, the caller's.</param>
    internal bool AbsorbPast(AggregationPartition earlier, ref int[]? numbers)
    {
        bool overdraws = OverdrawFrom();
        try
        {
            MergeFrom(earlier, ref numbers);
        }
        finally
        {
            OverdrawTo(overdraws);
        }

        return Overdrew();
    }

    /// <summary>
    /// <see cref="AbsorbPast"/> on a sorted key of one column, whose groups go out in the order of their rows:
    /// <paramref name="earlier"/> holds the last value met and the null alone. A value this partition did not meet comes
    /// before every one it did, and takes the last number: <see cref="Front"/> tells it.
    /// </summary>
    internal bool AbsorbOpen(AggregationPartition earlier, ref int[]? numbers)
    {
        bool overdraws = OverdrawFrom();
        try
        {
            int before = Keys!.Count;
            int[] map = MergeFrom(earlier, ref numbers, apart: null);
            if (earlier.LastValueGroup is >= 0 and int open)
            {
                Front = map[open] >= before ? map[open] : -1;
                LastValueGroup = LastValueGroup < 0 ? map[open] : LastValueGroup;
            }
        }
        finally
        {
            OverdrawTo(overdraws);
        }

        return Overdrew();
    }

    /// <summary>The group that comes before every other of a sorted key, though its number does not (<see cref="AbsorbOpen"/>); -1 when the numbers tell.</summary>
    internal int Front { get; private set; } = -1;

    /// <summary>The partition's arrays taken past the budget from now on; whether they were before.</summary>
    private bool OverdrawFrom()
    {
        bool overdraws = _arrays?.Overdraws ?? false;
        if (_arrays is { } arrays)
        {
            arrays.Overdraws = true;
        }

        return overdraws;
    }

    private void OverdrawTo(bool overdraws)
    {
        if (_arrays is { } arrays)
        {
            arrays.Overdraws = overdraws;
        }
    }

    /// <summary>Whether the arrays were taken past the budget, the partition relieved.</summary>
    private bool Overdrew()
    {
        bool overdrawn = _arrays is { Overdrawn: true };
        _arrays?.Relieved();
        return overdrawn;
    }

    /// <summary>
    /// Folds in the partition of the range of rows after this one's, as its batches would have been
    /// folded: its groups mapped onto this one's by key, the new ones numbered after, in the order
    /// they were met; the streaming component of each, and the last value met, carried over.
    /// </summary>
    /// <param name="next">The partition of the next range.</param>
    /// <param name="numbers">The numbers of the groups of a partition past those every thread shares (<see cref="Numbers"/>), the caller's.</param>
    internal void Follow(AggregationPartition next, ref int[]? numbers)
    {
        int before = Keys!.Count;
        Scratch.Grow(ref _followMap, next.Keys!.Count);
        Span<int> map = _followMap.AsSpan(0, next.Keys.Count);
        ReadOnlySpan<int> all = Numbers.Upto(map.Length, ref numbers);
        next.Keys.MergeInto(Keys, all, map);
        for (int i = 0; i < Slots.Length; i++)
        {
            Slots[i].EnsureGroups(Keys.Count);
            if (_inputs[i] != Settled)
            {
                Slots[i].MergeFrom(next.Slots[i], all, map);
            }
        }

        if (_componentKeys is null)
        {
            LastValueGroup = next.LastValueGroup >= 0 ? map[next.LastValueGroup] : LastValueGroup;
            return;
        }

        // The values of the streaming component the new groups hold, in this partition's numbers.
        Scratch.Grow(ref _followComponents, next._componentKeys!.Count);
        Span<int> components = _followComponents.AsSpan(0, next._componentKeys.Count);
        next._componentKeys.MergeInto(_componentKeys, Numbers.Upto(components.Length, ref numbers), components);
        Scratch.GrowKeeping(ref _componentOf, Keys.Count);
        for (int g = 0; g < map.Length; g++)
        {
            if (map[g] >= before)
            {
                _componentOf[map[g]] = components[next._componentOf[g]];
            }
        }

        LastValueGroup = next.LastValueGroup >= 0 ? components[next.LastValueGroup] : LastValueGroup;
    }

    /// <summary>Folds another partition into this one, its groups mapped onto this one's by key.</summary>
    /// <param name="other">The partition folded in.</param>
    /// <param name="numbers">The numbers of the groups of a partition past those every thread shares (<see cref="Numbers"/>), the caller's.</param>
    /// <param name="apart">The slots left to merge apart, by parts of their pairs (<see cref="IPairedSlot"/>); null for none.</param>
    /// <returns>The map of the other's groups onto this one's.</returns>
    internal int[] MergeFrom(AggregationPartition other, ref int[]? numbers, bool[]? apart) =>
        MergeFrom(other, ref numbers, apart, kept: true)!;

    /// <summary>
    /// <see cref="MergeFrom(AggregationPartition, ref int[], bool[])"/> for a caller that keeps no map: the
    /// map rented from the pool and given back, where every lane merged in series made one.
    /// </summary>
    internal void MergeFrom(AggregationPartition other, ref int[]? numbers) => MergeFrom(other, ref numbers, apart: null, kept: false);

    private int[]? MergeFrom(AggregationPartition other, ref int[]? numbers, bool[]? apart, bool kept)
    {
        // The map the caller keeps is its own; one it does not, a block of the pool.
        int count = Keys is null ? 1 : other.Keys!.Count;
        int[]? owned = kept ? new int[count] : null;
        Block<int> rented = owned is null ? Buffers.Blocks.Rent<int>(count) : default;
        Span<int> map = owned is not null ? owned : rented.AsSpan();
        if (Keys is null)
        {
            map[0] = 0;
        }
        else
        {
            other.Keys!.MergeInto(Keys, Numbers.Upto(count, ref numbers), map);
            foreach (AggregateSlot slot in Slots)
            {
                slot.EnsureGroups(Keys.Count);
            }
        }

        ReadOnlySpan<int> all = Numbers.Upto(count, ref numbers);
        for (int i = 0; i < Slots.Length; i++)
        {
            if (_inputs[i] != Settled && (apart is null || !apart[i]))
            {
                Slots[i].MergeFrom(other.Slots[i], all, map);
            }
        }

        Buffers.Blocks.Return(rented);
        return owned;
    }

    /// <summary>The input of an aggregate settled before the scan, which is never stepped.</summary>
    internal const int Settled = -2;

    /// <summary>
    /// The rows a range of one group must average for its batch to be folded a range at a time:
    /// below, the call per aggregate and per range outweighs the rows it folds, and the batch is
    /// folded row by row instead.
    /// </summary>
    internal const int ShortRange = 64;

    /// <summary>The aggregate's input over the batch: its column, and the rows the scan kept, or those its filter keeps of them.</summary>
    private BatchInput Input(long number, CanonicalArena arena, int slot, int rows, ReadOnlySpan<ulong> selection)
    {
        int column = _inputs[slot];
        int filter = _filterOf[slot];
        int order = _orders is null ? -1 : _orders[slot];
        return new BatchInput(
            number, arena, column >= 0 ? _nodes[column] : -1, rows, filter < 0 ? selection : _masks!.Selection(filter), _startRow, _settled,
            order >= 0 ? _nodes[order] : -1, Piece);
    }

    /// <summary>Whether the aggregate has rows of the batch to fold: none when its filter keeps none.</summary>
    private bool Folds(int slot) => _filterOf[slot] < 0 || !_masks!.KeepsNone(_filterOf[slot]);

    // Each slot's twin (TwinOf), made at the first batch.
    private int[]? _twins;

    /// <summary>
    /// The slot that folds in <paramref name="slot"/>'s pass (<see cref="AggregateSlot.StepRowsPaired"/>), or
    /// -1: the next one of the same type, the same aggregate over another column, both unfiltered, their
    /// states in the same records, among the first 64 slots; each slot the twin of one at most.
    /// </summary>
    private int TwinOf(int slot)
    {
        if (_twins is null)
        {
            int[] twins = new int[Slots.Length];
            twins.AsSpan().Fill(-1);
            ulong taken = 0;
            for (int i = 0; i < Math.Min(Slots.Length, 64); i++)
            {
                if (((taken >> i) & 1) != 0 || _inputs[i] == Settled || _filterOf[i] >= 0 || Slots[i].Bound is not { } records)
                {
                    continue;
                }

                for (int j = i + 1; j < Math.Min(Slots.Length, 64); j++)
                {
                    if (((taken >> j) & 1) == 0 && _inputs[j] != Settled && _filterOf[j] < 0 && Slots[j].GetType() == Slots[i].GetType()
                        && ReferenceEquals(Slots[j].Bound, records))
                    {
                        twins[i] = j;
                        taken |= (1UL << i) | (1UL << j);
                        break;
                    }
                }
            }

            _twins = twins;
        }

        return _twins[slot];
    }

    /// <summary>
    /// The slot of a count of rows in the records, unfiltered, and the fixed slot that can carry it in its
    /// own pass: unfiltered too, its state in the same record, and when <paramref name="large"/> records
    /// pass the cache, a state of 16 bytes at most (<see cref="CarriedBytes"/>). The carrier is -1 when no
    /// slot can; both are when there is no such count.
    /// </summary>
    private (int Count, int Carrier) CountCarrier(bool large)
    {
        int count = Array.FindIndex(Slots, slot => slot is CountSlot<uint> or CountSlot<long>);
        if (count < 0 || _filterOf[count] >= 0 || Slots[count].Bound is not { } records)
        {
            return (-1, -1);
        }

        for (int i = 0; i < Slots.Length; i++)
        {
            if (i != count && _filterOf[i] < 0 && Slots[i].CarriesCount && ReferenceEquals(Slots[i].Bound, records)
                && (!large || Slots[i].StateBytes <= 16))
            {
                return (count, i);
            }
        }

        return (count, -1);
    }
}

/// <summary>The scan an aggregation runs on, whatever its record type.</summary>
internal abstract class AggregationHost
{
    internal abstract ScanSource Source { get; }

    internal abstract ScanCounters Counters { get; }

    internal abstract ScanSpec Spec();

    /// <summary>Claims the scan for its one sink.</summary>
    internal abstract void Begin();

    internal abstract void End();

    internal async ValueTask<AggregationOutcome> RunAsync(AggregationPlan plan, CancellationToken cancellationToken, VortexExpr? rows = null)
    {
        Begin();
        try
        {
            return await Execution.HeldLane.StepAsync(Source.Session.Lanes, () => AnswerAsync(plan, rows, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            End();
        }
    }

    private async ValueTask<AggregationOutcome> AnswerAsync(AggregationPlan plan, VortexExpr? rows, CancellationToken cancellationToken)
    {
        ScanSpec spec = await AlignedSpecAsync(plan, rows, cancellationToken).ConfigureAwait(false);
        AggregationOutcome outcome = await AggregationEngine.RunAsync(Source, spec, Counters, plan, cancellationToken).ConfigureAwait(false);
        if (plan.Ordered)
        {
            try
            {
                await GrowthReads.SettleAsync(outcome, Source, spec, Counters, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                outcome.Delivered();
                throw;
            }
        }

        if (plan.Chosen.Length > 0)
        {
            // The columns of the chosen rows, read once every group's row is known.
            int count = outcome.Keys?.Count ?? 1;
            Block<int> groups = Blocks.Rent<int>(count);
            try
            {
                for (int g = 0; g < count; g++)
                {
                    groups[g] = g;
                }

                await ChosenFetch.FetchAsync(outcome, Source, spec, Counters, new BlockSlice<int>(groups, 0, count), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                outcome.Delivered();
                throw;
            }
            finally
            {
                Blocks.Return(groups);
            }
        }

        return outcome;
    }

    /// <summary>
    /// Runs a grouped query that does not stream: its pass, then its operators on groups, the chosen
    /// rows fetched for the groups the first operator that reads one is given, or else for the
    /// groups delivered (<see cref="GroupSelection.ApplyAsync"/>).
    /// </summary>
    /// <param name="query">The query.</param>
    /// <param name="builder">What builds the batches of the parts a core delivers one at a time.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The merged states and keys, and the groups delivered, in order, before the result's window.</returns>
    internal async ValueTask<(AggregationOutcome Outcome, Block<int> Groups, int Count)> RunAsync(AggregationQuery query, PartBuilder builder, CancellationToken cancellationToken)
    {
        Begin();
        try
        {
            query.Plan.HoldsNoGroup();
            ScanSpec spec = await AlignedSpecAsync(query.Plan, query.RowFilter, cancellationToken, query.Operators).ConfigureAwait(false);

            // The first groups of an order on the key, or of any order where the key is sorted: each lane keeps the best
            // it has met alone; with no order, one lane keeps the first it met.
            KeyTop? top = KeyTop.Of(query) ?? KeyTop.ClosedOf(query, Source) ?? KeyTop.FirstOf(query);

            // With no order nor window over the groups, a core delivers them part by part.
            bool parted = query.Plan.CoreParted && top is null && !Array.Exists(query.Operators, op => op is GroupOrder or GroupWindow);
            AggregationOutcome outcome;
            try
            {
                outcome = await AggregationEngine.RunAsync(Source, spec, Counters, query.Plan, cancellationToken, top, parted, builder, query.Exports).ConfigureAwait(false);
            }
            catch (VortexMemoryException refused) when (refused.OfTop)
            {
                // The budget does not hold the first groups of the order: every group goes through the scratch instead.
                top = null;
                outcome = await AggregationEngine.RunAsync(Source, spec, Counters, query.Plan, cancellationToken, top, parted, builder, query.Exports).ConfigureAwait(false);
            }

            query.Plan.Held(Math.Max(top?.Peak ?? 0, outcome.Keys?.Count ?? 1));
            if (outcome.Parts is not null && query.GathersParts)
            {
                // Groups spilled under an order or a window: the reader takes the rows of every part through them, each part
                // through the filters before them as it comes.
                return (outcome, default, 0);
            }

            try
            {
                (Block<int> groups, int count) = await GroupSelection.ApplyAsync(query, outcome, spec, cancellationToken).ConfigureAwait(false);
                return (outcome, groups, count);
            }
            catch
            {
                outcome.Delivered();
                throw;
            }
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// The plan of the pass the aggregation would run, before the statistics settle any of it, with the window it applies and
    /// the question it answers, <paramref name="operators"/> on its groups.
    /// </summary>
    internal async ValueTask<ScanPlan> ExplainAsync(AggregationPlan plan, bool analyze, CancellationToken cancellationToken, VortexExpr? rows = null, GroupOperator[]? operators = null)
    {
        AggregateSlot?[] settled = new AggregateSlot?[plan.Aggregates.Length];
        (ColumnShape[] columns, _) = AggregationEngine.Columns(plan, settled);
        (ScanSpec spec, VortexExpr? window) = await AlignAsync(plan, rows, operators, cancellationToken).ConfigureAwait(false);
        ScanSpec pass = AggregationEngine.PassSpec(spec, columns, plan, Source.Schema);

        // The states the pass would ask for, and the blocks a dataset would settle, as the run asks them, so that a source that
        // keeps them says per object what it reads.
        AggregationPlan? settles = Source.Rows.SettlesBlocks && ZoneSettling.Applies(pass, plan) ? plan : null;
        if (pass.Options.UseSynopses && Source.States is not null && StateRequest.Of(plan, settled, top: null) is { } states)
        {
            pass = pass with { Answering = new StatesAsked(states, Settles: settles) };
        }
        else if (settles is not null)
        {
            pass = pass with { Answering = new StatesAsked(Settles: settles) };
        }

        ScanPlan explained = await Source.PlanAsync(pass, analyze, cancellationToken).ConfigureAwait(false);
        return window is null ? explained : explained with { Window = window };
    }

    /// <summary>The scan's spec, its filter joined with <paramref name="rows"/>: the conjuncts on a group's key, which filter rows.</summary>
    internal ScanSpec Spec(VortexExpr? rows)
    {
        ScanSpec spec = Spec();

        // A conjunct on a key through a table, as one on its column (spec G, 5).
        rows = TableFunctions.Preimages(rows);
        return rows is null ? spec : spec with { Filter = spec.Filter is { } filter ? Expr.Logical(true, filter, rows) : rows };
    }

    /// <summary>
    /// <see cref="Spec(VortexExpr?)"/> for an aggregation of <paramref name="plan"/>, <paramref name="operators"/> on its
    /// groups, its filter the one the source applies under <see cref="ScanOptions.AlignWindow"/>
    /// (<see cref="IStatesCapability.AlignAsync"/>), whose range the metrics then give: every read of the aggregation, the
    /// statistics', the states' and the rows', answers that one.
    /// </summary>
    internal async ValueTask<ScanSpec> AlignedSpecAsync(AggregationPlan plan, VortexExpr? rows, CancellationToken cancellationToken, GroupOperator[]? operators = null)
    {
        (ScanSpec spec, VortexExpr? window) = await AlignAsync(plan, rows, operators, cancellationToken).ConfigureAwait(false);
        Counters.Window = window;
        return spec;
    }

    /// <summary>
    /// The spec <see cref="AlignedSpecAsync"/> gives, the question an aggregate of the scan's, and the range its filter
    /// applies when the source grew it; null when it grew none.
    /// </summary>
    private async ValueTask<(ScanSpec Spec, VortexExpr? Window)> AlignAsync(AggregationPlan plan, VortexExpr? rows, GroupOperator[]? operators, CancellationToken cancellationToken)
    {
        ScanSpec spec = Spec(rows);
        spec = spec with { Query = spec.Query?.Aggregating(plan, operators) };
        if (!spec.Options.AlignWindow || !spec.Options.UseSynopses || Source.States is not { } kept || spec.MatchesNothing || spec.Filter is null
            || StateRequest.Of(plan, new AggregateSlot?[plan.Aggregates.Length], top: null) is not { } states
            || await kept.AlignAsync(spec, states, cancellationToken).ConfigureAwait(false) is not { } aligned)
        {
            return (spec, null);
        }

        return (spec with { Filter = aligned.Filter }, aligned.Window);
    }
}

/// <summary>
/// Runs an aggregation: the file statistics when they are the answer, then one pass over the blocks
/// in their encoded form, split into chunk-aligned ranges aggregated concurrently when the scan's
/// degree of parallelism allows, and merged at the end.
/// </summary>
internal static class AggregationEngine
{
    internal static async ValueTask<AggregationOutcome> RunAsync(
        ScanSource source, ScanSpec spec, ScanCounters metrics, AggregationPlan plan, CancellationToken cancellationToken, KeyTop? top = null, bool parted = false,
        PartBuilder? builder = null, bool exports = false)
    {
        IAggregateNode[] aggregates = plan.Aggregates;
        AggregateSlot?[] settled = new AggregateSlot?[aggregates.Length];
        plan.ReadNothingAgain();

        // A run that gives its states rather than its answers (AggregationQuery.Exports) takes none from the file statistics,
        // an answer they give being no state; a count of rows from the structures is one.
        if (!exports && !plan.Grouped && StatisticsView.For(source, spec) is { } statistics)
        {
            for (int i = 0; i < aggregates.Length; i++)
            {
                settled[i] = aggregates[i].Settle(statistics);
            }
        }

        if (!plan.Grouped && OnlyCountsLeft(aggregates, settled))
        {
            // A count reads no column: the terminal answers it from the structures, a pass would
            // decode. A count or an any of filtered rows is the scan's, its filter joined.
            long count = -1;
            AggregateSlot[] answers = new AggregateSlot[aggregates.Length];
            for (int i = 0; i < aggregates.Length; i++)
            {
                if (settled[i] is { } answer)
                {
                    answers[i] = answer;
                    continue;
                }

                RowFilter? filter = aggregates[i].Filter;
                if (filter is null)
                {
                    count = count >= 0 ? count : (await source.Rows.AnswerAsync(spec, LogicalShape.Count, metrics, cancellationToken).ConfigureAwait(false)).Rows;
                    answers[i] = new SettledSlot<long>(count) { CountsRows = true };
                    continue;
                }

                ScanSpec rows = filter.IsNothing ? spec with { MatchesNothing = true } : spec with { Filter = Joined(spec.Filter, filter) };
                answers[i] = aggregates[i].Kind == AggregateKind.Any
                    ? new SettledSlot<bool>((await source.Rows.AnswerAsync(rows, LogicalShape.Any, metrics, cancellationToken).ConfigureAwait(false)).Rows > 0)
                    : new SettledSlot<long>((await source.Rows.AnswerAsync(rows, LogicalShape.Count, metrics, cancellationToken).ConfigureAwait(false)).Rows);
            }

            return new AggregationOutcome(plan, answers, null, Blocks.Allocate<int>(1));
        }

        (ColumnShape[] columns, int[] inputs) = Columns(plan, settled);
        bool sorted = plan.Keys.Length == 1 && IsSorted(source, plan.Keys[0]);
        KeyFacts? facts = plan.Grouped ? await FactsAsync(source, plan.Keys, cancellationToken).ConfigureAwait(false) : null;
        ScanSpec pass = PassSpec(spec, columns, plan, source.Schema);

        // The blocks the zone maps answer are not read: the pass's mask has them dead, and each
        // partition folds them as its rows reach them.
        ZoneSettling? settling = await ZoneSettling.PlanAsync(source, pass, plan, metrics, cancellationToken).ConfigureAwait(false);
        if (settling is null && source.Rows.SettlesBlocks && ZoneSettling.Applies(pass, plan))
        {
            // A dataset settles each object's blocks as it reads it, those no delete marked a row of, and the rows of the
            // others as before, states or rows: the pass names the aggregation, and its mask is the dataset's.
            pass = pass with { Answering = new StatesAsked(Settles: plan) };
        }

        if (settling is not null)
        {
            pass = settling.Pass(pass);
        }

        // A source that keeps states of some of its rows, a dataset's synopses, answers those as states,
        // for a pass whose every aggregate and key a state answers whole: asked before the rows are cut, so
        // that the cut leaves whole what states answer. The blocks a dataset settles stay asked beside them,
        // for the objects it reads as rows.
        else if (pass.Options.UseSynopses && source.States is not null && StateRequest.Of(plan, settled, top) is { } states)
        {
            pass = pass with { Answering = new StatesAsked(states, Settles: pass.Answering?.Settles) };
        }

        // On several lanes the structures are read once, before the rows are cut, so that the cut
        // shares the live blocks, not the file's: a filter that keeps a few contiguous blocks keeps
        // every lane busy, rather than the one whose rows hold them. The settling read them already.
        int degree = Degree(source, pass);
        if (settling is null && degree > 1 && pass.Take is null && pass.Filter is { } kept && pass.Options.UseStatistics && source is FileScanSource file)
        {
            BlockMask? live = await ZonePruningPlan
                .RefineAsync(file.File, file.File.LayoutTree, FunctionFieldExpr.Ranges(kept), cancellationToken, steps: null, metrics, pass.Options.UseIndexes)
                .ConfigureAwait(false);
            pass = pass with { Analysis = new ScanAnalysis(live) };
        }

        // A file's rows are cut here, at its chunks; another source cuts its own, a dataset at its objects.
        AggregationPartition[] partitions;
        RowRange[]? ranges = Ranges(source, pass, degree)
            ?? (degree > 1 && pass.Take is null && !pass.MatchesNothing && source is not FileScanSource
                ? source.Tasks is { } tasks ? await tasks.PiecesAsync(pass, degree, cancellationToken).ConfigureAwait(false) : null
                : null);
        // What the lanes' tables and the merge hold, reserved in the session's budget as they grow,
        // brought down to the result once the groups are merged and given back when it is delivered;
        // all of it as soon as the query fails. The aggregation is where its question starts.
        QueryMemory memory = QueryMemory.Start(source.Session);

        // The pass and its merge run from end to end: what they hold comes back with nothing from outside.
        using QueryMemory.Doing running = memory.Runs();
        GroupCore? core = null;
        CorePressure? pressure = null;

        // What the lanes write to the scratch when the budget holds them no more and the core cannot take
        // them: no file until one does.
        SpillScope? spill = plan.LanesSpill ? new SpillScope(source.Session.Options, memory, source.Session.Lanes) : null;
        try
        {
            // The lanes' batches under the budget, then each lane's working memory admitted: on fewer
            // lanes when its budget is short.
            int asked = ranges is null ? 1 : Math.Min(degree, ranges.Length);

            // A query whose groups the lanes' tables alone hold, which spill under pressure: its batches of
            // new groups, on every lane at once, a sixteenth of the ceiling at most, which is what a lane
            // takes past the budget before it writes its table. Asked only of a budget that would cut them.
            int spilledRow = spill is not null && plan.Grouped && !sorted && top is null
                && memory.Ceiling / 16 / asked / LaneRowBytes < GroupBatches.Rows && !GroupCore.Holds(plan, settled, source, facts) ? LaneRowBytes : 0;
            pass = Batched(pass, memory, asked, spilledRow);
            if (top is { Closed: true, Kept: > KeyTop.MostClosedAlone } && asked == 1)
            {
                top = null;
            }

            // Lanes that read ahead over a source that copies its reads hold their splits in flight beside
            // their working memory, admitted with it: the largest split of the layout, so many a lane. A pass on
            // one lane reads ahead too over a store whose read is a round trip, its decode then the caller's, as
            // many splits as the lanes of a wide pass read together: each of its reads waited on the one before.
            bool roundTrips = source.Cost?.ReadsRoundTrips == true;
            bool readsAhead = ranges is not null || roundTrips;
            long splitBytes = readsAhead ? source.Cost?.ReadAheadBytes(pass) ?? 0 : 0;
            (int lanes, int ahead) = await AdmitAsync(memory, asked, pass.Options.BatchRows, spilledRow, splitBytes, roundTrips, cancellationToken).ConfigureAwait(false);

            // A lane's table reads its slots ahead once past its share of a cache: one lane alone has a cache of its own.
            plan.ReadAheadBytes = lanes > 1 ? GroupCore.LaneCacheBytes : AggregationPlan.AloneReadAheadBytes;

            // The core holds the groups once a lane's cache fills: each lane's
            // partition is then its cache, which no table of groups sized on the source's rows fills.
            core = GroupCore.Of(plan, settled, columns, inputs, source, facts, sorted, top, lanes, memory);
            if (core is not null)
            {
                facts = GroupCore.CacheFacts(facts);
            }

            // Without it, the core a lane turns to when its budget cannot let its table grow: made then,
            // never before, for a query it can hold, on two lanes or more, where the lanes' tables hold a
            // group once each and the core once; on one, where the core spills its parts to the scratch,
            // which a lane's table cannot.
            KeyFacts? tableFacts = facts;
            pressure = core is null && plan.CoreUnderPressure && plan.Grouped && !sorted && top is null && (lanes > 1 || plan.CoreSpills || plan.CoreTurnAt is not null)
                ? new CorePressure(
                    lean => GroupCore.Holding(
                        plan, settled, columns, inputs, source, tableFacts, sorted, top: null, lanes, memory, lean || (plan.CoreLanes is null && !GroupCore.Fits(lanes, memory.Ceiling))),
                    lanes)
                : null;

            if (ranges is null)
            {
                AggregationPartition only = new AggregationPartition(plan, settled, columns, inputs, sorted, source: source, facts: facts, memory: memory)
                {
                    Top = top,
                    NumbersWhole = plan.NumberWhole,
                    LaysPairs = plan.LaysPairs && core is null && top is null,
                    Core = core?.Lane(),
                    Pressure = pressure,
                    Spill = spill,
                    Spilling = spilledRow > 0,
                    ExpectedRows = core is null && top is null ? source.Statistics?.RowBound ?? -1 : -1,
                    DenseRows = plan.NumberWhole && core is null && pass is { Filter: null, Rows: null, Take: null, MatchesNothing: false }
                        ? source.Statistics?.RowBound ?? -1
                        : -1,
                };
                if (core is { Lean: true })
                {
                    only.ReserveExactly();
                }

                if (settling is not null)
                {
                    only.Settle(settling, pass.Rows ?? new RowRange(0, long.MaxValue));
                }

                partitions = [only];
                plan.Watch?.Invoke(partitions);
                using (only.Reads())
                {
                    await RunPartitionAsync(source, readsAhead ? pass with { ReadAhead = ahead } : pass, metrics, only, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (!parted || builder is null || !only.HoldsSpan)
                {
                    only.DropUnmet();
                }

                only.FoldsNoMore();
                if (splitBytes > 0)
                {
                    memory.LetGo(ahead * splitBytes);
                }
            }
            else
            {
                // A worker per lane, each with its partition from one range to the next: the merge
                // stays in as many parts as lanes, however many ranges the queue holds.
                partitions = new AggregationPartition[lanes];
                for (int p = 0; p < partitions.Length; p++)
                {
                    partitions[p] = new AggregationPartition(plan, settled, columns, inputs, sorted, source: source, facts: facts, memory: memory)
                    {
                        Top = top is { FirstMet: true } ? null : top,
                        NumbersWhole = plan.NumberWhole,
                        LaysPairs = plan.LaysPairs && core is null && top is null,
                        Core = core?.Lane(),
                        Pressure = pressure,
                        TurnOnNew = pressure is not null && plan.CoreOnNew && lanes >= (plan.CoreLanes ?? GroupCore.DefaultLanes)
                            && facts?.Rows is long sourceRows && sourceRows >= lanes * AggregationPartition.LaneRows,
                        TurnOnSpread = pressure is not null && plan.CoreScattered && lanes >= (plan.CoreLanes ?? GroupCore.DefaultLanes),
                        ExpectedRows = core is null && top is null && source.Statistics?.RowBound is long bound and >= 0 ? bound / lanes : -1,
                        Spill = spill,
                        Spilling = spilledRow > 0,
                        Lanes = lanes,
                        DenseRows = plan.NumberWhole && plan.MergeInParts is null && core is null && pass is { Filter: null, Rows: null, Take: null, MatchesNothing: false }
                            ? source.Statistics?.RowBound ?? -1
                            : -1,
                    };
                    if (core is { Lean: true })
                    {
                        partitions[p].ReserveExactly();
                    }
                }

                if (pressure is not null)
                {
                    pressure.Lanes = partitions;
                }

                plan.Watch?.Invoke(partitions);

                // Lanes that judge their key on their first rows start across the source, unless the
                // zones settle blocks in the order of the rows.
                bool fan = settling is null && plan.Fan && Array.Exists(partitions, partition => partition.TurnOnNew || partition.TurnOnSpread);
                await RunQueueAsync(source, pass, metrics, partitions, ranges, settling, fan, ahead, spill?.Retirement, cancellationToken).ConfigureAwait(false);

                // The reads in flight end with the pass.
                if (splitBytes > 0)
                {
                    memory.LetGo(lanes * ahead * splitBytes);
                }
            }

            long merging = Stopwatch.GetTimestamp();

            // The lanes that retired under pressure left their groups in a table of their own, merged with
            // the lanes' at the end.
            AggregationPartition[] tables = spill?.Retirement.Retired is { } retired ? [.. partitions, retired] : partitions;
            if (parted && builder is not null && pressure is not { Turned: true } && SpanMerge.Of(tables) is { } spanned)
            {
                // Every lane numbers the key's span whole: merged a run of the span at a time, each run built into its
                // batches by whoever merged it.
                pressure?.Settle();
                spill?.Dispose();
                plan.LastKeyBlocks = KeyBlocks(tables);
                long few = JoinFew(tables, spanned[0]);
                SpanMerge spans = new SpanMerge(spanned, plan, settled, source);
                AggregationRun run = Gathered(partitions, Stopwatch.GetTimestamp() - merging, spanned.Length > 1 ? spans.Parts : 0, few);
                plan.LastRun = run with { MergeEntries = spanned.Length > 1 ? Entries(run) : 0 };
                plan.LastGroups = 0;
                (GroupKeys none, AggregateSlot[] noSlots) = spans.Empty();
                memory.LetGo(partitions.Length * Working(pass.Options.BatchRows));
                MergedParts runs = new MergedParts(
                    spans, builder, Math.Min(lanes - 1, spans.Parts), source.Session.Lanes, plan, memory, cut: 0, merging, cancellationToken);
                return Counted(new AggregationOutcome(plan, noSlots, none, default) { Parts = runs }, memory, All);
            }

            // A key in the order of the rows, read out of a stream, has no core to turn to: tables whose merge in parts
            // would not fit twice over go to the scratch, and their parts come back from it one at a time.
            if (pressure is null && core is null && spill is not null && builder is not null && tables.Length > 1
                && Array.TrueForAll(tables, static table => table.Keys is not null) && !memory.CanGrow(2 * MergeAhead(tables)))
            {
                return await SpilledAsync(partitions, tables, plan, settled, inputs, lanes, source, memory, spill, builder, pass, merging, cancellationToken).ConfigureAwait(false);
            }

            AggregationPartition[] merged = await MergeSpansAsync(tables, lanes, source, pressure, cancellationToken).ConfigureAwait(false);

            // A lane wrote its table to the scratch, the core unable to hold the groups: every lane's goes
            // there too, and the result comes back from the runs part by part.
            if (Array.Exists(tables, table => table.Evicted))
            {
                return await SpilledAsync(partitions, tables, plan, settled, inputs, lanes, source, memory, spill!, builder, pass, merging, cancellationToken).ConfigureAwait(false);
            }

            plan.LastKeyBlocks = KeyBlocks(tables);

            // Under pressure: a lane turned during the pass, or the merge of the lanes'
            // tables in parts would not fit twice over, its estimate falling a few hundred kilobytes short
            // at times, which no merge in parts can take back. The lanes that did not turn merge in series into the largest
            // of them, each let go once merged, which takes no more than the largest's growth. Then, if
            // lanes turned, the largest empties its table into the core with the memory the others gave
            // back, and the core ends the query; else the largest holds the result.
            if (pressure is not null && merged.Length > 1 && (pressure.Turned || !memory.CanGrow(2 * MergeAhead(merged))))
            {
                AggregationPartition? largest = MergeUnturned(merged);
                if (pressure.Made is { Engaged: true } pressed && largest is not null)
                {
                    await largest.TurnAtEndAsync(pressed, cancellationToken).ConfigureAwait(false);
                }
                else if (largest is not null)
                {
                    merged = [largest];
                }
            }

            pressure?.Settle();
            if ((core ?? pressure?.Made) is { Engaged: true } engaged)
            {
                // The sub-tables are the result; the lanes' caches die with the pass. A lane that never
                // turned to the core under pressure empties its table into it as a cache; one merged into
                // another is gone.
                AggregationPartition[] joined = Array.FindAll(partitions, partition => partition.Keys is not null);
                foreach (AggregationPartition partition in joined)
                {
                    partition.Join(engaged);
                }

                if (parted && builder is not null)
                {
                    // Part by part: each part's batches built as it is applied, while the others apply,
                    // the part let go then; the first batch once the first part is; the result starts with no
                    // group. What the lanes held is given back, the core's account counting the rest exactly.
                    CoreParts applying = await engaged.FinishPartedAsync(joined, lanes, plan, builder, cancellationToken).ConfigureAwait(false);
                    plan.LastRun = Gathered(partitions, Stopwatch.GetTimestamp() - merging, 0, 0) with { Core = engaged.Run() };
                    plan.LastGroups = 0;
                    foreach (AggregationPartition partition in partitions)
                    {
                        partition.LetGo();
                    }

                    memory.LetGo(partitions.Length * Working(pass.Options.BatchRows));
                    (GroupKeys none, AggregateSlot[] noSlots) = engaged.Empty();
                    AggregationOutcome first = new AggregationOutcome(plan, noSlots, none, default) { Parts = applying };
                    return Counted(first, memory, All);
                }

                (GroupKeys held, AggregateSlot[] heldSlots, long heldBytes, CorePart[] spilled) = await engaged.FinishAsync(joined, lanes, cancellationToken).ConfigureAwait(false);
                plan.LastRun = Gathered(partitions, Stopwatch.GetTimestamp() - merging, 0, heldBytes) with { Core = engaged.Run() };
                (Block<int> heldOrder, bool heldLent) = LentWholeOrder(held.Count);
                AggregationOutcome outcome = new AggregationOutcome(plan, heldSlots, held, heldOrder, held.Count) { OrderLent = heldLent, Core = engaged };
                if (spilled.Length == 0)
                {
                    foreach (AggregationPartition partition in partitions)
                    {
                        partition.Release();
                    }

                    return Counted(outcome, memory, heldBytes);
                }

                // Parts spilled: the groups held in memory first, then each part brought back alone.
                // The core's account counts what it holds exactly, which the result keeps; what the lanes
                // held, their caches and their admission, is given back.
                foreach (AggregationPartition partition in partitions)
                {
                    partition.LetGo();
                }

                memory.LetGo(partitions.Length * Working(pass.Options.BatchRows));
                outcome.Parts = new CoreParts(engaged, spilled, plan, builder ?? (plan.Emitter is not null ? null : throw new InvalidOperationException("A group by whose core spills delivers its parts through a builder.")));
                return Counted(outcome, memory, All);
            }

            (GroupKeys? keys, AggregateSlot[] slots, int parts, long mergedBytes, MergedParts? delivery, long entries) =
                await MergeAsync(merged, plan, settled, inputs, lanes, source, memory, spill, parted ? builder : null, merging, cancellationToken).ConfigureAwait(false);
            if (delivery is not null)
            {
                // Part by part: the result starts with no group, the parts come as they are merged
                // and built, the lanes' tables let go once the last is merged. What the lanes held to
                // fold their batches is given back now.
                plan.LastGroups = 0;
                memory.LetGo(partitions.Length * Working(pass.Options.BatchRows));
                AggregationOutcome first = new AggregationOutcome(plan, slots, keys, default) { Parts = delivery };
                return Counted(first, memory, All);
            }

            plan.LastRun = (Gathered(partitions, Stopwatch.GetTimestamp() - merging, parts, mergedBytes) with { MergeEntries = entries }).Spilled(spill);
            spill?.Dispose();

            // The lanes' tables die with the merge, but the one a merge in series kept as the result,
            // which goes back to the pool once delivered.
            long result = mergedBytes;
            AggregationPartition? whole = null;
            foreach (AggregationPartition partition in tables)
            {
                if (ReferenceEquals(partition.Slots, slots))
                {
                    result = partition.Footprint;
                    whole = partition;
                }
                else
                {
                    partition.Release();
                }
            }

            // Groups as they were first met, or part after part: an order is asked for, with OrderBy.
            // Rented from the pool, and given back with the result.
            if (keys is null)
            {
                return Counted(new AggregationOutcome(plan, slots, keys, Blocks.Allocate<int>(1)) { Kept = whole }, memory, result);
            }

            (Block<int> order, bool lent) = LentWholeOrder(keys.Count);
            return Counted(new AggregationOutcome(plan, slots, keys, order, keys.Count) { Kept = whole, OrderLent = lent }, memory, result);
        }
        catch
        {
            // A spill's scratch closes with the query that failed: its file goes now, not at a collection.
            (core ?? pressure?.Made)?.CloseSpill();
            spill?.Dispose();
            memory.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The result of a group by whose lanes wrote their tables to the scratch: every lane's table written
    /// there too, its memory and the lanes' given back, then the parts read back from the runs one at a
    /// time, the builder making each one's batches. The parts are a power of two of the runs' 256
    /// sections, as few as keep each part's table and the workers that build ahead within half the room
    /// the budget leaves; the workers, as many as the lanes but one at most.
    /// </summary>
    private static async ValueTask<AggregationOutcome> SpilledAsync(
        AggregationPartition[] partitions, AggregationPartition[] tables, AggregationPlan plan, AggregateSlot?[] settled, int[] inputs, int lanes, ScanSource source,
        QueryMemory memory, SpillScope spill, PartBuilder? builder, ScanSpec pass, long merging, CancellationToken cancellationToken)
    {
        if (builder is null)
        {
            throw new VortexUnsupportedException(
                "a spilled group by read whole",
                ComponentKind.Feature,
                "This group by's groups went to the scratch, and come back a part at a time; read its result as batches or records rather than whole, or give its session a larger QueryMemoryBudget.");
        }

        // An index of the lanes' kind, empty: what the parts' tables are made from (GroupKeys.ForSpill).
        GroupKeys kind = partitions[0].Keys!.Fresh();

        // One table after the other, the lanes' and the retired lanes': each gives back its table before
        // the next takes what writing its own asks past the budget.
        foreach (AggregationPartition table in tables)
        {
            await table.EvictAsync(cancellationToken).ConfigureAwait(false);
        }

        plan.LastKeyBlocks = KeyBlocks(tables);
        long bytes = 0;
        List<SpillRun> runs = [];
        foreach (AggregationPartition table in tables)
        {
            bytes += table.EvictedTables.Bytes;
            runs.AddRange(table.Runs ?? []);
        }

        long entries = 0;
        foreach (SpillRun run in runs)
        {
            entries += run.Entries;
        }

        AggregationRun gathered = Gathered(partitions, 0, 0, 0) with { MergeEntries = entries };
        foreach (AggregationPartition table in tables)
        {
            table.LetGo();
        }

        memory.LetGo(partitions.Length * Working(pass.Options.BatchRows));

        // What an entry of a run costs a part's table: its bytes in the runs, times what the lanes' tables
        // held over what they wrote, their slack and their pages, a fourth at most. Twice that a part, its
        // table and its builder's batches, the runs' entries counting a key once a run. As few parts as
        // keep one under half the room the budget leaves, the estimate erring; then as many workers as
        // that half holds parts at once beside the reader's, each one building and one built and waiting,
        // none when a part takes it all: the reader merges each part itself. No fewer parts than a merge in memory has: whole
        // where the budget held it, a table of four million groups came back on one core, sixteen being free.
        long written = 0;
        foreach (SpillRun run in runs)
        {
            written += run.Bytes;
        }

        double slack = Math.Clamp((double)bytes / Math.Max(1, written), 1, 4);
        long perEntry = Math.Max(1, (long)(slack * written / Math.Max(1, entries)));
        long room = memory.Room;
        int bits = BitOperations.Log2((uint)Math.Min(SpillRun.Sections, Parts(lanes, (int)Math.Min(entries, int.MaxValue), PartGroups)));
        while (bits < SpillRun.SectionBits && 2 * (entries >> bits) * perEntry > room / 2)
        {
            bits++;
        }

        long part = Math.Max(1, 2 * (entries >> bits) * perEntry);
        int workers = (int)Math.Clamp(((room / 2 / part) - 1) / 2, 0, Math.Max(0, lanes - 1));
        int readBytes = (int)Math.Clamp(room / 16 / ((2 * workers) + 1), SpillBuffer.PageOf(memory, workers + 1), 64L << 20);

        // With no worker, the reader merges the parts in order, and reads each run a stretch after the other.
        SpillRun[] read = [.. runs];
        RunsAhead? ahead = null;
        if (workers == 0)
        {
            read = await LaneRuns.GatheredAsync(read, 1 << bits, memory, spill, room, cancellationToken).ConfigureAwait(false);
            ahead = RunsAhead.TryMake(Array.ConvertAll(read, static run => run.Span), (long)read.Length << bits, memory, room);
        }

        RunMerge merge = new RunMerge(read, kind, plan, settled, inputs, source, memory, spill, bits, readBytes, ahead);
        plan.LastRun = (gathered with { MergeParts = merge.Parts }).Spilled(spill);
        MergedParts delivery = new MergedParts(merge, builder, Math.Min(workers, merge.Parts), source.Session.Lanes, plan, memory, 0, merging, cancellationToken);
        (GroupKeys none, AggregateSlot[] noSlots) = merge.Empty();
        plan.LastGroups = 0;
        AggregationOutcome first = new AggregationOutcome(plan, noSlots, none, default) { Parts = delivery };
        return Counted(first, memory, All);
    }

    /// <summary>What <see cref="Counted"/> keeps of a result whose memory stays as it is: everything.</summary>
    private const long All = -1;

    /// <summary>
    /// The first <paramref name="count"/> groups of <paramref name="order"/>, as the merge gives them, or, under
    /// <see cref="AggregationPlan.ShuffledOrder"/>, a copy of them alone shuffled by a draw the process's seed and the
    /// groups' count make: the same for two identical queries of a process, and unlike the merge's.
    /// </summary>
    internal static Block<int> Shuffled(Block<int> order, int count)
    {
        if (!AggregationPlan.ShuffledOrder || count < 2)
        {
            return order;
        }

        Block<int> shuffled = Blocks.Allocate<int>(count);
        order.AsSpan(0, count).CopyTo(shuffled);
        new Random(unchecked((int)(MergeHash.Seed ^ (ulong)count))).Shuffle(shuffled.AsSpan());
        return shuffled;
    }

    /// <summary>
    /// The order of a whole result, the groups 0 to <paramref name="count"/> less one, rented from the
    /// pool a power of two long: the identity a result's keys made new at every query. Under the tests'
    /// shuffle, the shuffled copy is the result's, and the rented one goes back at once.
    /// </summary>
    internal static (Block<int> Order, bool Lent) LentWholeOrder(int count)
    {
        Block<int> order = LentOrder(count);
        Block<int> shuffled = Shuffled(order, count);
        if (!shuffled.SameBytes(order))
        {
            Blocks.Return(order);
            return (shuffled, false);
        }

        return (order, order.Length > 0);
    }

    /// <summary>
    /// The groups 0 to <paramref name="count"/> less one in their order, in a block of the pool a power
    /// of two long, so that the parts of a query take the same bytes again, and the next query those
    /// this one gave back: given back once the groups are built into their batches. Rented past the
    /// budget: it is held only while its part is built, and the part's keys and states hold several
    /// times its bytes.
    /// </summary>
    internal static Block<int> LentOrder(int count)
    {
        if (count == 0)
        {
            return default;
        }

        Block<int> order = Blocks.Rent<int>(Scratch.Capacity(count, 0));
        for (int g = 0; g < count; g++)
        {
            order[g] = g;
        }

        return order;
    }

    /// <summary>
    /// The result keeps <paramref name="bytes"/> of its query's memory, what its groups hold, and the
    /// order they are delivered in, until it is delivered; the rest is given back. With <see cref="All"/>,
    /// everything it holds stays as it is: its parts, merged in the background, reserve and give back as
    /// they come.
    /// </summary>
    private static AggregationOutcome Counted(AggregationOutcome outcome, QueryMemory memory, long bytes)
    {
        // Kept whole, nothing is read twice: the held bytes read as the argument and read again in Keep let a part a
        // worker reserved in between be given back here, then again once read, under four lanes on four cores.
        if (bytes != All)
        {
            memory.Keep(bytes + ((long)outcome.Order.Length * sizeof(int)));
        }

        outcome.Memory = memory;
        outcome.Plan.LastGroups = outcome.Count;
        outcome.Plan.LastPeakBytes = memory.Peak;
        return outcome;
    }

    /// <summary>The key blocks the lanes grouped, by how, summed over their tables and caches.</summary>
    private static (long ByRange, long ByCode, long Hashed) KeyBlocks(AggregationPartition[] partitions)
    {
        (long range, long code, long hashed) = (0, 0, 0);
        foreach (AggregationPartition partition in partitions)
        {
            (long byRange, long byCode, long byHash) = partition.Blocks;
            range += byRange;
            code += byCode;
            hashed += byHash;
        }

        return (range, code, hashed);
    }

    /// <summary>
    /// What a lane holds besides its tables, reserved for it before the pass: a batch's scratch, its
    /// keys' homes, the decoding of its columns. A quarter of a megabyte a lane on the bench's files,
    /// measured; four times that, for wider rows.
    /// </summary>
    private const long LaneBytes = 1 << 20;

    /// <summary>The least working memory a lane is admitted with, whatever its batches.</summary>
    private const long LeastLaneBytes = 64 * 1024;

    /// <summary>The bytes a row of a lane's batch takes in its scratch: its group, its key's home, its values.</summary>
    private const long RowBytes = 16;

    /// <summary>
    /// The tables a lane holds within the working memory it was admitted with, a quarter of a megabyte:
    /// a query of few groups reserves nothing past its admission, where a megabyte ahead a lane would
    /// take fourteen for tables of a few kilobytes.
    /// </summary>
    internal const long LaneTables = LaneBytes / 4;

    /// <summary>
    /// The lanes a query starts on, as <see cref="TryAdmit(QueryMemory, ref int, int, int, long, bool, out int, out long)"/>
    /// admits them. When its budget has no room for one lane, it waits: holding nothing yet, it takes its turn for the lane's working memory behind the reservations that wait
    /// already, and starts once the work that holds the room gives it back, or once no other work goes on that would.
    /// </summary>
    /// <exception cref="OperationCanceledException">The wait was cancelled.</exception>
    internal static async ValueTask<int> AdmitAsync(QueryMemory memory, int lanes, int batchRows, CancellationToken cancellationToken)
    {
        (int admitted, _) = await AdmitAsync(memory, lanes, batchRows, 0, 0, false, cancellationToken).ConfigureAwait(false);
        return admitted;
    }

    /// <summary>
    /// <see cref="AdmitAsync(QueryMemory, int, int, CancellationToken)"/> with the splits each lane reads ahead: none for the
    /// one lane a wait admits.
    /// </summary>
    internal static async ValueTask<(int Lanes, int Ahead)> AdmitAsync(
        QueryMemory memory, int lanes, int batchRows, int spilledRow, long splitBytes, bool roundTrips, CancellationToken cancellationToken)
    {
        // Work that waits for memory goes first, however little a question that comes asks.
        long laneBytes = Working(batchRows);
        if (memory.LineIsEmpty && TryAdmit(memory, ref lanes, batchRows, spilledRow, splitBytes, roundTrips, out int ahead, out laneBytes))
        {
            return (lanes, ahead);
        }

        // One lane's working memory, the least a question goes on with: past the ceiling, one question at a time, once nothing
        // else goes on that would give some back.
        await memory.TakeInTurnAsync(laneBytes, cancellationToken).ConfigureAwait(false);
        memory.Measure(laneBytes);
        return (1, 0);
    }

    /// <summary>As many of <paramref name="lanes"/> lanes that read nothing ahead as the budget has the room for now, their working memory reserved and measured; false, nothing reserved, when it has none for one.</summary>
    internal static bool TryAdmit(QueryMemory memory, ref int lanes, int batchRows) =>
        TryAdmit(memory, ref lanes, batchRows, spilledRow: 0, splitBytes: 0, roundTrips: false, out _, out _);

    /// <summary>
    /// Each lane's working memory reserved and measured, <paramref name="lanes"/> of them if the budget grants it, else half
    /// as many, down to one; false, nothing reserved, when it does not grant one, <paramref name="laneBytes"/> then that
    /// lane's working memory. It follows the batches: <paramref name="batchRows"/> rows of scratch, when the scan sets them,
    /// between a sixteenth of a megabyte and a megabyte; a megabyte when the scan decides.
    /// </summary>
    /// <remarks>
    /// With it, over a source that copies its reads, <paramref name="ahead"/> splits of <paramref name="splitBytes"/> bytes at
    /// most: the lane's share of <see cref="ReadAheadTotal"/>, two at least; under a budget short of them, one fewer at a time
    /// down to none, before the lanes are halved, the lanes left reading their share again as far as they fit. A lane without
    /// reads ahead waits on each of its reads. Nothing is reserved for a source that reads in place, whose lanes read their
    /// share ahead. Over a store whose read is a round trip, <paramref name="roundTrips"/>, the lanes read ahead together as
    /// many splits as hold <see cref="ReadAheadTarget"/> bytes (<see cref="TotalAhead"/>).
    /// </remarks>
    internal static bool TryAdmit(QueryMemory memory, ref int lanes, int batchRows, int spilledRow, long splitBytes, bool roundTrips, out int ahead, out long laneBytes)
    {
        long working = Working(batchRows);
        int total = roundTrips ? TotalAhead(splitBytes) : ReadAheadTotal;
        ahead = AheadOf(lanes, total);
        laneBytes = working + (splitBytes * ahead);

        // Their working memory a quarter of the ceiling at most: past it, their tables share the rest so
        // thinly that each one's batch of new groups outgrows its share, and lanes that spill would
        // write a run a batch. Lanes whose tables spill, their batches of new groups a sixteenth of it:
        // what they take past the budget before they write their tables (Batched).
        // What they read ahead, a quarter of what the questions under the budget may each count on: four questions whose reads
        // took a quarter of the ceiling each left their tables none of it, and wrote a run of a hundred values a batch.
        long share = Math.Min(memory.Ceiling, memory.Share);
        while (lanes > 1)
        {
            if (splitBytes > 0 && ahead > 0 && 4 * lanes * laneBytes > share)
            {
                laneBytes = working + (splitBytes * --ahead);
                continue;
            }

            if (4 * lanes * laneBytes <= memory.Ceiling && 16L * lanes * Math.Max(batchRows, 1_024) * spilledRow <= memory.Ceiling)
            {
                break;
            }

            lanes = Math.Max(1, lanes / 2);
            ahead = AheadOf(lanes, total);
            laneBytes = working + (splitBytes * ahead);
        }

        TrimAlone(lanes, working, splitBytes, memory.Ceiling, ref ahead, ref laneBytes);
        while (!memory.TryGrow(lanes * laneBytes))
        {
            if (splitBytes > 0 && ahead > 0)
            {
                laneBytes = working + (splitBytes * --ahead);
                continue;
            }

            if (lanes == 1)
            {
                return false;
            }

            lanes = Math.Max(1, lanes / 2);
            ahead = AheadOf(lanes, total);
            laneBytes = working + (splitBytes * ahead);
            TrimAlone(lanes, working, splitBytes, memory.Ceiling, ref ahead, ref laneBytes);
        }

        memory.Measure(lanes * laneBytes);
        return true;
    }

    /// <summary>
    /// A lane alone reads ahead past its two as far as a quarter of the ceiling, as lanes together keep their working
    /// memory to it, so that its table keeps the rest: <paramref name="ahead"/> cut until it does.
    /// </summary>
    private static void TrimAlone(int lanes, long working, long splitBytes, long ceiling, ref int ahead, ref long laneBytes)
    {
        while (lanes == 1 && splitBytes > 0 && ahead > BatchAsyncEnumerator.ReadAheadSplits && 4 * laneBytes > ceiling)
        {
            laneBytes = working + (splitBytes * --ahead);
        }
    }

    /// <summary>
    /// The splits the lanes of a pass read ahead together, over a store whose read is a round trip: sixteen, what
    /// eight lanes reading two each keep in flight, where fourteen lanes read no faster at four each than at two. One
    /// lane alone, two splits in flight, took 50 s to read 4.6 GB from a store of 5 ms over a link of 10 Gb/s, its
    /// decode 15 s of them; at sixteen, 9.7 s.
    /// </summary>
    internal const int ReadAheadTotal = 16;

    /// <summary>
    /// The bytes the lanes of a pass keep in flight together over a store whose read is a round trip: a link's bandwidth
    /// times its latency, with a margin, 10 Gb/s by 5 ms being 6.25 MB. Splits of 120 KB then keep sixty-four reads in
    /// flight where sixteen leave the latency to bound a scan of rows: the rows holding a flag of the logs, over a store
    /// 5 ms away, waited 2.4 s on 5,472 reads at sixteen; a percentile over 540 M rows took 5.5 s at sixteen and 1.9 s
    /// at sixty-four, with as many reads let in flight, against 1.6 s for the link alone
    /// (<c>vortex-queries --micro paths --design --profile s3</c>).
    /// </summary>
    internal const long ReadAheadTarget = 16L << 20;

    /// <summary>The most splits the lanes of a pass read ahead together, whatever their size.</summary>
    internal const int ReadAheadMost = 64;

    /// <summary>
    /// The splits the lanes of a pass read ahead together over a store whose read is a round trip, each of
    /// <paramref name="splitBytes"/> bytes at most: as many as hold <see cref="ReadAheadTarget"/>, between
    /// <see cref="ReadAheadTotal"/> and <see cref="ReadAheadMost"/>.
    /// </summary>
    internal static int TotalAhead(long splitBytes) =>
        splitBytes <= 0 ? ReadAheadTotal : (int)Math.Clamp(ReadAheadTarget / splitBytes, ReadAheadTotal, ReadAheadMost);

    /// <summary>The splits each of <paramref name="lanes"/> lanes reads ahead: its share of <paramref name="total"/>, two at least.</summary>
    private static int AheadOf(int lanes, int total) => Math.Max(BatchAsyncEnumerator.ReadAheadSplits, total / Math.Max(lanes, 1));

    /// <summary>Gives back the working memory of <paramref name="lanes"/> lanes <see cref="TryAdmit(QueryMemory, ref int, int)"/> admitted, their batches of <paramref name="batchRows"/> rows.</summary>
    internal static void Dismiss(QueryMemory memory, int lanes, int batchRows) => memory.LetGo(lanes * Working(batchRows));

    /// <summary>The working memory a lane is admitted with, its batches of <paramref name="batchRows"/> rows, or the scan's.</summary>
    internal static long Working(int batchRows) => batchRows > 0 ? Math.Clamp(batchRows * RowBytes, LeastLaneBytes, LaneBytes) : LaneBytes;

    /// <summary>
    /// The bytes a row of a lane's batch may come to hold under the core, its budget short: its scratch,
    /// its entry, and the group it may add to the lane's cache before the cache is measured, past its
    /// capacity.
    /// </summary>
    private const int CoreRowBytes = 72;

    /// <summary>
    /// The bytes a row of a lane's batch may come to hold in a table that spills: its scratch, and a new
    /// group's key, record and states, a text key of a few dozen bytes or a text's extremes. A guess, not a
    /// measure: the batch is cut before its rows are read.
    /// </summary>
    internal const int LaneRowBytes = 128;

    /// <summary>
    /// The pass with its lanes' batches under <paramref name="memory"/>'s budget: what a batch may come to
    /// hold on every one of <paramref name="lanes"/> lanes, a quarter of the ceiling at most, in batches
    /// of a power of two from 1 024 rows; the scan's own when the budget leaves them room, as the
    /// process's does. Lanes whose tables spill, at <paramref name="spilledRow"/> bytes a row, a sixteenth
    /// of it: a lane folds its batch before it writes its table, and the peak passes the ceiling by that.
    /// </summary>
    internal static ScanSpec Batched(ScanSpec pass, QueryMemory memory, int lanes, int spilledRow = 0)
    {
        // The pass's scans count their reads and their batches under the question's account, and the sources below take
        // its memory for what they reserve.
        if (pass.Memory is null)
        {
            pass = pass.Under(memory);
        }

        int asked = pass.Options.BatchRows > 0 ? pass.Options.BatchRows : GroupBatches.Rows;
        long room = spilledRow > 0 ? memory.Ceiling / 16 / Math.Max(1, lanes) / spilledRow : memory.Ceiling / 4 / Math.Max(1, lanes) / CoreRowBytes;
        if (room >= asked)
        {
            return pass;
        }

        int rows = (int)Math.Max(1_024, BitOperations.RoundUpToPowerOf2((ulong)Math.Max(1, room)) / 2);
        return rows >= asked ? pass : pass with { Options = pass.Options with { BatchRows = rows } };
    }

    /// <summary>
    /// What a merge of <paramref name="partitions"/> reserves at least: the places it cuts their groups by,
    /// and twice the largest partition's groups at what a group costs the lanes, the first parts' tables.
    /// Past what its budget grants, the core ends the query instead.
    /// </summary>
    private static long MergeAhead(AggregationPartition[] partitions)
    {
        long groups = 0;
        long most = 0;
        long bytes = 0;
        foreach (AggregationPartition partition in partitions)
        {
            int count = partition.Keys?.Count ?? 0;
            groups += count;
            most = Math.Max(most, count);
            bytes += partition.Footprint;
        }

        long perGroup = groups > 0 ? Math.Max(1, bytes / groups) : 0;
        return (groups * (sizeof(int) + sizeof(byte))) + (2 * most * perGroup);
    }

    /// <summary>
    /// Under pressure: the lanes that did not turn to the core, at the end of the pass,
    /// or those of them that ran out of rows, <paramref name="ended"/>, during it, merged in series into
    /// the largest of them, each let go once merged. The merge holds the tables it has not reached and
    /// the largest's growth, never a table of its own beside them: memory falls as it goes.
    /// </summary>
    /// <returns>The largest, which holds their groups; null when every lane turned.</returns>
    internal static AggregationPartition? MergeUnturned(AggregationPartition[] partitions, bool ended = false)
    {
        // Which lanes ran out of rows is read once: one that does while the others are merged would join them with the values
        // no row met still among its groups. It merges its own table in its turn.
        AggregationPartition[] unturned = Array.FindAll(partitions, partition => partition.Core is null && partition.Keys is not null && (!ended || partition.HasEnded));
        AggregationPartition? largest = null;
        foreach (AggregationPartition partition in unturned)
        {
            // A lane whose key numbers its span whole still holds the values no row met, which are no groups.
            partition.DropUnmet();
            partition.Trim();
            if (largest is null || partition.Keys!.Count > largest.Keys!.Count)
            {
                largest = partition;
            }
        }

        int[]? numbers = null;
        foreach (AggregationPartition partition in unturned)
        {
            if (!ReferenceEquals(partition, largest))
            {
                largest!.MergeFrom(partition, ref numbers);
                largest.Recount();
                partition.LetGo();
                partition.Gave();
            }
        }

        return largest;
    }

    /// <summary>The groups of a run's lanes before their merge, together.</summary>
    private static long Entries(AggregationRun run)
    {
        long entries = 0;
        foreach (AggregationRun.Lane lane in run.Lanes)
        {
            entries += lane.Groups;
        }

        return entries;
    }

    /// <summary>The groups of the <paramref name="tables"/> whose lanes met too few rows to number their span whole, merged into <paramref name="first"/>, whose key does, and each let go.</summary>
    /// <returns>The bytes those tables held, which the run counts with the others' (<see cref="AggregationRun.StateBytes"/>).</returns>
    private static long JoinFew(AggregationPartition[] tables, AggregationPartition first)
    {
        long held = 0;
        int[]? numbers = null;
        foreach (AggregationPartition table in tables)
        {
            if (table.HoldsSpan)
            {
                continue;
            }

            if (table.Keys!.Count > 0)
            {
                first.MergeFrom(table, ref numbers);
                first.Recount();
            }

            held += table.Footprint;
            table.LetGo();
        }

        return held;
    }

    /// <summary>
    /// The lanes whose keys number one span whole merged into the first of them, for a result read whole: number by number,
    /// the lanes taking runs of the span side by side, as <see cref="SpanMerge"/> merges them for one delivered by parts. The
    /// first then drops the values no row met, its groups in the order of their values. Every table is a table of the groups
    /// met after, whether two of them held a span or not.
    /// </summary>
    /// <returns>The tables left to merge: <paramref name="tables"/>, less those merged here.</returns>
    private static async ValueTask<AggregationPartition[]> MergeSpansAsync(
        AggregationPartition[] tables, int degree, ScanSource source, CorePressure? pressure, CancellationToken cancellationToken)
    {
        AggregationPartition[] whole = Array.FindAll(tables, static table => table.HoldsSpan);
        if (whole.Length == 0)
        {
            return tables;
        }

        AggregationPartition first = whole[0];
        if (whole.Length > 1 && pressure is not { Turned: true } && SpanMerge.Takes(whole) && first.Keys!.ValueSpan is { } span)
        {
            int words = (int)((span.Span + 63) >> 6);
            AggregationPartition[] spans = whole;
            await Execution.Lanes.ForAsync(
                source.Session.Lanes, (words + SpanMerge.PartWords - 1) / SpanMerge.PartWords, degree,
                run => SpanMerge.MergeRun(spans, run * SpanMerge.PartWords, Math.Min(words, (run + 1) * SpanMerge.PartWords)),
                cancellationToken).ConfigureAwait(false);
            foreach (AggregationPartition other in whole.AsSpan(1))
            {
                first.MergePastSpan(other);
            }

            tables = Array.FindAll(tables, table => ReferenceEquals(table, first) || !table.HoldsSpan);
            whole = [first];
        }

        foreach (AggregationPartition table in whole)
        {
            table.DropUnmet();
        }

        return tables;
    }

    /// <summary>The parts a parallel merge cuts the key space into, at most.</summary>
    private const int MostParts = 256;

    /// <summary>The groups of the largest partition a part takes at least: with fewer, handing out a part costs more than merging it.</summary>
    private const int PartGroups = 512;

    /// <summary>
    /// As <see cref="PartGroups"/>, where a group holds a sketch (<see cref="AggregateSlot.HoldsSketches"/>), of a kilobyte or
    /// more: a thousand groups' percentiles, merged in series from 16 lanes, took as long as the lanes' whole work.
    /// </summary>
    private const int PartSketches = 16;

    /// <summary>
    /// The partitions' groups merged into one outcome. With few groups, in series, into the partition
    /// that holds the most, whose cells stay where they are. With many, the key space cut into parts
    /// by the top bits of a hash of the keys seeded for the merge, a power of two of them, at most
    /// twice the degree (<see cref="Parts"/>): each part merged from every partition by a task the
    /// merge's workers take from a queue, and the parts read as one, without a copy. With
    /// <paramref name="builder"/>, the parts delivered one at a time instead, each built into its
    /// batches by whoever merged it (<see cref="MergedParts"/>).
    /// </summary>
    /// <returns>The merged keys and slots, and the parts merged: the partitions merged into the largest, in series; or, part by part, no group and the parts to come.</returns>
    private static async ValueTask<(GroupKeys? Keys, AggregateSlot[] Slots, int Parts, long Merged, MergedParts? Delivery, long Entries)> MergeAsync(
        AggregationPartition[] partitions, AggregationPlan plan, AggregateSlot?[] settled, int[] inputs, int degree, ScanSource source, QueryMemory memory,
        SpillScope? spill, PartBuilder? builder, long started, CancellationToken cancellationToken)
    {
        int largest = 0;
        for (int p = 1; p < partitions.Length; p++)
        {
            largest = (partitions[p].Keys?.Count ?? 0) > (partitions[largest].Keys?.Count ?? 0) ? p : largest;
        }

        // In parts, every entry of every partition goes into a fresh table, at twice what an entry
        // costs the merge in series once its part is cut and its table made: they pay when a worker's
        // share of that is below the entries the series would merge into the largest. Measured, two
        // lanes merge faster in series, eight in parts, four about alike.
        AggregationPartition biggest = partitions[largest];
        int parts = biggest.Keys is null ? 1 : plan.MergeParts ?? Parts(degree, biggest.Keys.Count, HoldSketches(biggest.Slots, inputs) ? PartSketches : PartGroups);
        long entries = 0;
        foreach (AggregationPartition partition in partitions)
        {
            entries += partition.Keys?.Count ?? 0;
        }

        long serial = entries - (biggest.Keys?.Count ?? 0);

        // Pairs laid as their rows gave them have few groups for their number, and are counted by parts of their values once
        // the groups are numbered alike: those go in series, or their pairs are made each lane's table first.
        plan.LastLaidPairs = 0;
        foreach (AggregationPartition partition in partitions)
        {
            plan.LastLaidPairs += partition.LaidPairs;
        }

        bool laid = plan.LastLaidPairs > 0;
        bool inParts = plan.MergeInParts ?? (!laid && parts > 1 && 2 * entries < Math.Min(degree, parts) * serial);
        if (laid && inParts)
        {
            laid = false;
            await Execution.Lanes.ForAsync(
                source.Session.Lanes, partitions.Length, degree, partition => Array.ForEach(partitions[partition].Slots, static slot => slot.Settle()), cancellationToken)
                .ConfigureAwait(false);
        }

        // The pass done, a lane's table grows no more but by a merge into it: the room it kept for a
        // doubling goes back to the budget, for the merge's own.
        for (int p = 0; p < partitions.Length; p++)
        {
            if (p != largest)
            {
                partitions[p].Trim();
            }
        }

        if (partitions.Length == 1 || biggest.Keys is null || !inParts)
        {
            // Over the whole scan, a slot one lane spilled merges every lane's runs and values apart, part by part, its answer
            // in the largest's slot and the others' emptied: the merge in series adds nothing more. One no lane spilled does
            // too, when the budget holds no table of the lanes' values beside theirs.
            for (int s = 0; biggest.Keys is null && s < biggest.Slots.Length; s++)
            {
                if (inputs[s] == AggregationPartition.Settled)
                {
                    continue;
                }

                AggregateSlot[] lanes = Array.ConvertAll(partitions, partition => partition.Slots[s]);
                if (Array.Exists(lanes, static lane => lane.Spilled)
                    || (spill is not null && lanes.Length > 1 && lanes[largest].SpillsAlone && !memory.CanGrow(AggregateSlot.FootprintOf(lanes))))
                {
                    biggest.Trim();
                    await biggest.Slots[s].MergeSpilledAsync(lanes, spill!, new Execution.Spread(source.Session.Lanes, degree), memory, cancellationToken).ConfigureAwait(false);
                }
            }

            // Into the largest, which takes past the budget rather than fail: each merge ends in a table given back.
            biggest.TakesPast();

            // The keys and the states in series, into the largest; a distinct count's pairs, when they
            // are many, apart, by parts of the pairs taken side by side.
            int[]? numbers = null;
            bool[]? apart = laid || (partitions.Length > 1 && degree > 1) ? Paired(partitions, inputs) : null;
            int[][]? maps = apart is null ? null : new int[partitions.Length][];
            for (int p = 0; p < partitions.Length; p++)
            {
                if (p == largest)
                {
                    continue;
                }

                // The maps kept for the pairs merged apart; with none, each lent and given back.
                if (maps is not null)
                {
                    maps[p] = biggest.MergeFrom(partitions[p], ref numbers, apart);
                }
                else
                {
                    biggest.MergeFrom(partitions[p], ref numbers);
                }

                biggest.Recount();
            }

            if (apart is not null)
            {
                await MergePairedAsync(partitions, largest, maps!, apart, new Execution.Spread(source.Session.Lanes, degree), memory, cancellationToken).ConfigureAwait(false);
            }

            return (biggest.Keys, biggest.Slots, partitions.Length - 1, 0, null, serial);
        }

        parts = Math.Max(parts, 2);
        using CancellationTokenSource failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = failed.Token;
        GroupKeys[] keysOf = new GroupKeys[partitions.Length];
        for (int p = 0; p < partitions.Length; p++)
        {
            keysOf[p] = partitions[p].Keys!;
        }

        // What the partitions share is merged once: a composite's indexes of its columns.
        await keysOf[0].RebaseAsync(keysOf, source.Session.Lanes, degree, token).ConfigureAwait(false);

        biggest.Trim();
        long laneBytes = 0;
        long laneGroups = 0;
        foreach (AggregationPartition partition in partitions)
        {
            laneBytes += partition.Footprint;
            laneGroups += partition.Keys!.Count;
        }

        // Each partition's groups by part, a task each: hashed, counted, placed. The places, an int a
        // group, and its part, a byte, reserved before.
        long cut = laneGroups * (sizeof(int) + sizeof(byte));
        await memory.TakeInTurnAsync(cut, token).ConfigureAwait(false);
        memory.Measure(cut);

        // Partitions that number one span of values by value are cut by value, each part numbered by value
        // over its run of the span: no hash, no probe, no table that grows.
        (long Least, ulong Span)? values = keysOf[0].ValueSpan;
        for (int p = 1; p < keysOf.Length && values is not null; p++)
        {
            values = keysOf[p].ValueSpan == values ? values : null;
        }

        bool byValue = values is not null && plan.MergeByValue;
        ulong seed = MergeHash.Seed;
        int shift = 64 - BitOperations.Log2((uint)parts);
        Block<int>[] placed = new Block<int>[partitions.Length];
        Block<int>[] starts = new Block<int>[partitions.Length];

        // Each partition cut on a lane of the session's, the caller's among them, the question's degree at most.
        await Execution.Lanes.ForAsync(
            source.Session.Lanes, partitions.Length, degree,
            partition => (placed[partition], starts[partition]) = Cut(keysOf[partition], seed, shift, parts, byValue), token).ConfigureAwait(false);

        // Each part merged from every partition, the parts taken from a queue. A part's groups are
        // reserved before they come (PartMerge.MergeAsync); what a group costs, the lanes' tables tell.
        long perGroup = laneGroups > 0 ? Math.Max(1, laneBytes / laneGroups) : 64;
        PartMerge merge = new PartMerge(partitions, keysOf, placed, starts, parts, plan, settled, inputs, source, memory, byValue, perGroup);
        if (builder is not null)
        {
            // Part by part: each part built into its batches by the worker
            // that merged it, or by the reader, which merges the next rather than wait; the lanes'
            // tables and the places of their groups go once the last part is merged.
            (GroupKeys none, AggregateSlot[] noSlots) = merge.Empty();
            plan.LastRun = Gathered(partitions, Stopwatch.GetTimestamp() - started, parts, 0) with { MergeEntries = laneGroups };
            MergedParts delivery = new MergedParts(merge, builder, Math.Clamp(degree - 1, 1, parts), source.Session.Lanes, plan, memory, cut, started, cancellationToken);
            return (none, noSlots, parts, 0, delivery, laneGroups);
        }

        GroupKeys[] partKeys = new GroupKeys[parts];
        AggregateSlot[][] partSlots = new AggregateSlot[parts][];

        // Each part merged by an item on a lane of the session's, the parts taken from the merge's queue in its order.
        await Execution.Lanes.ForAsync(
            source.Session.Lanes, parts, Math.Min(degree, parts),
            async (item, stop) =>
            {
                if (merge.TryTake(out int part))
                {
                    (partKeys[part], partSlots[part], _, _) = await merge.MergeAsync(part, stop).ConfigureAwait(false);
                }
            },
            token).ConfigureAwait(false);
        long merged = 0;
        for (int part = 0; part < parts; part++)
        {
            merged += partKeys[part].Footprint + AggregateSlot.FootprintOf(partSlots[part]);
        }

        (GroupKeys joinedKeys, AggregateSlot[] joinedSlots, int joinedParts) = Joined(partKeys, partSlots, parts);
        return (joinedKeys, joinedSlots, joinedParts, merged, null, laneGroups);
    }

    /// <summary>The pairs past which a distinct count's merge in series goes by parts instead: below, handing the parts out costs more than the pairs.</summary>
    private const long PairedPairs = 1 << 16;

    /// <summary>Which slots of the partitions hold pairs enough to merge apart, by parts of their pairs, or pairs laid, however few; null when none does.</summary>
    private static bool[]? Paired(AggregationPartition[] partitions, int[] inputs)
    {
        AggregateSlot[] first = partitions[0].Slots;
        bool[]? apart = null;
        for (int s = 0; s < first.Length; s++)
        {
            if (inputs[s] == AggregationPartition.Settled || first[s] is not IPairedSlot)
            {
                continue;
            }

            long pairs = 0;
            bool laid = false;
            foreach (AggregationPartition partition in partitions)
            {
                IPairedSlot slot = (IPairedSlot)partition.Slots[s];
                pairs += slot.Pairs;
                laid |= slot.Laid;
            }

            if (laid || pairs >= PairedPairs)
            {
                apart ??= new bool[first.Length];
                apart[s] = true;
            }
        }

        return apart;
    }

    /// <summary>
    /// The slots <paramref name="apart"/> of every partition merged into the largest's, by parts of
    /// their pairs taken side by side: the largest's own groups as they are, every other partition's
    /// by its map onto the largest's, its keys merged before.
    /// </summary>
    private static async Task MergePairedAsync(
        AggregationPartition[] partitions, int largest, int[][] maps, bool[] apart, Execution.Spread spread, QueryMemory memory, CancellationToken cancellationToken)
    {
        AggregationPartition biggest = partitions[largest];
        int groups = biggest.Keys?.Count ?? 1;
        int[] own = new int[groups];
        for (int g = 0; g < groups; g++)
        {
            own[g] = g;
        }

        // The largest first, whose slot takes the counts.
        AggregationPartition[] lanes = new AggregationPartition[partitions.Length];
        int[][] ordered = new int[partitions.Length][];
        lanes[0] = biggest;
        ordered[0] = own;
        for (int p = 0, at = 1; p < partitions.Length; p++)
        {
            if (p != largest)
            {
                lanes[at] = partitions[p];
                ordered[at++] = maps[p];
            }
        }

        // Four parts a worker: a worker that took one part too many waits a quarter of a part's time.
        // Measured at fourteen lanes, 64 parts against 16 took a count over 10^7 users from 200 to 176 ms.
        int degree = spread.Degree;
        int parts = Math.Max(2, (int)BitOperations.RoundUpToPowerOf2((uint)(4 * degree)));
        for (int s = 0; s < apart.Length; s++)
        {
            if (!apart[s])
            {
                continue;
            }

            AggregateSlot[] slots = new AggregateSlot[lanes.Length];
            for (int p = 0; p < lanes.Length; p++)
            {
                slots[p] = lanes[p].Slots[s];
            }

            await ((IPairedSlot)slots[0]).MergeInPartsAsync(slots, ordered, groups, parts, spread, memory, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The parts a merge cuts its keys into: a power of two, at most twice the degree, and a part of <paramref name="least"/> groups of the largest partition at least.</summary>
    /// <remarks>
    /// A part gathers its entries from every partition, every <c>parts</c>-th group of each in
    /// effect: past a stride the prefetchers follow, each entry costs a miss of its own. Measured at
    /// fourteen lanes, 32, 64, 128 and 256 parts each merged slower than 16, by 10 to 250 %, though
    /// they balance the workers and fit a part's table in a core's private cache.
    /// </remarks>
    private static int Parts(int degree, int largest, int least)
    {
        int most = Math.Min(MostParts, Math.Min(2 * degree, largest / least));
        return most < 2 ? 1 : 1 << BitOperations.Log2((uint)most);
    }

    /// <summary>Whether a slot the rows are folded into holds a sketch a group.</summary>
    private static bool HoldSketches(AggregateSlot[] slots, int[] inputs)
    {
        for (int s = 0; s < slots.Length; s++)
        {
            if (inputs[s] != AggregationPartition.Settled && slots[s].HoldsSketches)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A partition's groups placed by part, the top bits of their keys' hashes, or of their numbers when <paramref name="byValue"/>; where each part's begin, and the end.</summary>
    private static (Block<int> Placed, Block<int> Starts) Cut(GroupKeys keys, ulong seed, int shift, int parts, bool byValue)
    {
        int count = keys.Count;
        Block<byte> partOf = Blocks.Rent<byte>(count);
        try
        {
            if (byValue)
            {
                keys.PartsByValue(64 - shift, partOf.AsSpan());
            }
            else
            {
                keys.Parts(seed, shift, partOf.AsSpan());
            }

            // The places and the starts rented from the pool for as long as the merge reads them: given
            // back with the lanes' tables (PartMerge.Release).
            Block<int> starts = Blocks.RentCleared<int>(parts + 1);
            for (int g = 0; g < count; g++)
            {
                starts[partOf[g] + 1]++;
            }

            for (int part = 0; part < parts; part++)
            {
                starts[part + 1] += starts[part];
            }

            Span<int> next = stackalloc int[parts];
            starts.AsSpan(0, parts).CopyTo(next);
            Block<int> placed = Blocks.Rent<int>(count);
            for (int g = 0; g < count; g++)
            {
                placed[next[partOf[g]]++] = g;
            }

            return (placed, starts);
        }
        finally
        {
            Blocks.Return(partOf);
        }
    }

    /// <summary>The parts read as one, the empty ones left out.</summary>
    internal static (GroupKeys Keys, AggregateSlot[] Slots, int Parts) Joined(GroupKeys[] partKeys, AggregateSlot[][] partSlots, int parts)
    {
        // The parts that hold groups, counted first, their numbers on the stack: a list grown a part
        // at a time was made again for every part a core built.
        Span<int> kept = parts <= MostParts ? stackalloc int[Math.Max(1, parts)] : new int[parts];
        int count = 0;
        for (int part = 0; part < parts; part++)
        {
            if (partKeys[part].Count > 0)
            {
                kept[count++] = part;
            }
        }

        if (count == 0)
        {
            kept[count++] = 0;
        }

        GroupKeys[] keys = new GroupKeys[count];
        int[] offsets = new int[count];
        int total = 0;
        for (int k = 0; k < count; k++)
        {
            keys[k] = partKeys[kept[k]];
            offsets[k] = total;
            total += keys[k].Count;
        }

        AggregateSlot[] slots = new AggregateSlot[partSlots[0].Length];
        for (int s = 0; s < slots.Length; s++)
        {
            AggregateSlot[] ofSlot = new AggregateSlot[count];
            for (int k = 0; k < count; k++)
            {
                ofSlot[k] = partSlots[kept[k]][s];
            }

            slots[s] = ofSlot[0].Joined(ofSlot, offsets);
        }

        return (new JoinedKeys(keys, offsets, total), slots, parts);
    }

    /// <summary>Awaits <paramref name="tasks"/>, cancelling the others through <paramref name="failed"/> once one fails.</summary>
    internal static async Task GuardedAsync(Task[] tasks, CancellationTokenSource failed)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            await failed.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The spec of the pass: the columns it reads, their encoded forms kept and counted as decoded
    /// only when an aggregate expands them, whole blocks with their selection, no key order, and no
    /// row's place read.
    /// </summary>
    internal static ScanSpec PassSpec(ScanSpec spec, ColumnShape[] columns, AggregationPlan plan, VortexSchema schema)
    {
        FieldMaskBuilder mask = new FieldMaskBuilder();
        foreach (ColumnShape column in columns)
        {
            mask.Include(column.Column.FieldPath);
        }

        // The columns the filters of filtered groups read, evaluated on each batch of the pass.
        List<FieldExpr> uses = new List<FieldExpr>(columns.Length);
        foreach (FieldExpr field in plan.Filters.Fields())
        {
            mask.Include(ToolPaths.Resolve(schema, field.Segments ?? field.Path.Split('.'), field.Path));
            uses.Add(field);
        }

        // A variant column every key, input and filter reads through one top-level key is read by
        // those keys alone.
        foreach (ColumnShape column in columns)
        {
            uses.Add(column.Field);
        }

        return spec with
        {
            VariantKeys = Indexes.VariantKeyReads.Of(uses, spec.Filter),

            // A column the keys read through functions alone, which a split whose zones give each function one value
            // takes from them; none for a chosen row, which reads its columns whole.
            ZoneKeys = plan.Chosen.Length == 0 ? Scanning.ZoneKeyReads.Of(uses, spec.Filter) : null,
            Projection = mask.Build(),
            KeepEncodings = true,
            SinkDecodes = true,

            // A chosen row is kept as its place in the source, and so is a run of points, which the batches then have to number.
            PositionsUnread = plan.Chosen.Length == 0 && !plan.Ordered,
            OrderPath = null,
            Descending = false,
            Options = spec.Options with { Compact = false },
        };
    }

    /// <summary>The columns an aggregation reads: the key's, then the inputs of the aggregates left after the statistics.</summary>
    internal static (ColumnShape[] Columns, int[] Inputs) Columns(AggregationPlan plan, AggregateSlot?[] settled)
    {
        List<ColumnShape> columns = [.. plan.Keys];
        int[] inputs = new int[plan.Aggregates.Length];
        for (int i = 0; i < inputs.Length; i++)
        {
            if (settled[i] is not null)
            {
                inputs[i] = AggregationPartition.Settled;
                continue;
            }

            ColumnShape? input = plan.Aggregates[i].Input;
            if (input is null)
            {
                inputs[i] = -1;
                continue;
            }

            int found = columns.FindIndex(known => known.Is(input));
            if (found < 0)
            {
                found = columns.Count;
                columns.Add(input);
            }

            inputs[i] = found;

            // The column an aggregate takes its points in the order of is read beside its input (OrderOf).
            if (plan.Aggregates[i].Order is { } order && !columns.Exists(known => known.Is(order)))
            {
                columns.Add(order);
            }
        }

        return ([.. columns], inputs);
    }

    /// <summary>The column each aggregate takes its points in the order of, among <paramref name="columns"/>; -1 for one of no order.</summary>
    internal static int[] OrderOf(AggregationPlan plan, ColumnShape[] columns)
    {
        int[] orders = new int[plan.Aggregates.Length];
        for (int i = 0; i < orders.Length; i++)
        {
            orders[i] = plan.Aggregates[i].Order is { } order ? Array.FindIndex(columns, known => known.Is(order)) : -1;
        }

        return orders;
    }

    /// <summary>
    /// Whether every answer left is a count the scan's structures give: of every row, and of the rows
    /// of one filter, a count or an any whose conditions are each a predicate true. Several filters
    /// are one pass, rather than a scan each.
    /// </summary>
    private static bool OnlyCountsLeft(IAggregateNode[] aggregates, AggregateSlot?[] settled)
    {
        string? filtered = null;
        for (int i = 0; i < aggregates.Length; i++)
        {
            if (settled[i] is not null)
            {
                continue;
            }

            IAggregateNode aggregate = aggregates[i];
            RowFilter? filter = aggregate.Filter;
            if (filter is null ? aggregate.Kind != AggregateKind.Count : aggregate.Kind is not (AggregateKind.Count or AggregateKind.Any))
            {
                return false;
            }

            if (filter is null || filter.IsNothing)
            {
                continue;
            }

            if (Array.Exists(filter.Conditions, condition => !condition.Holds) || (filtered is not null && !string.Equals(filtered, filter.Key, StringComparison.Ordinal)))
            {
                return false;
            }

            filtered = filter.Key;
        }

        return true;
    }

    /// <summary>The scan's filter and the conditions of a filter that are each a predicate true, joined.</summary>
    private static VortexExpr Joined(VortexExpr? scan, RowFilter filter)
    {
        VortexExpr? joined = scan;
        foreach (RowCondition condition in filter.Conditions)
        {
            joined = joined is null ? condition.Predicate : Expr.Logical(true, joined, condition.Predicate);
        }

        return joined!;
    }

    /// <summary>Whether the statistics say the key column is sorted, so that its rows come in runs of one key.</summary>
    internal static bool IsSorted(ScanSource source, ColumnShape key)
    {
        if (source is not FileScanSource file || !file.File.HasFileStatistics || key.Column.FieldPath.Length != 1 || !file.File.Schema.RootIsStruct
            || key.Field is VariantFieldExpr)
        {
            return false;
        }

        int index = key.Column.FieldPath[0];
        VortexFileStatistics statistics = file.File.Statistics;
        return index < statistics.Count && statistics[index].TryGetIsSorted(out bool sorted) && sorted;
    }

    /// <summary><see cref="Facts"/>, the bounds of a source that reads its structures first, a dataset's.</summary>
    internal static async ValueTask<KeyFacts> FactsAsync(ScanSource source, ColumnShape[] keys, CancellationToken cancellationToken)
    {
        bool[] sorted = new bool[keys.Length];
        KeyBounds?[] bounds = new KeyBounds?[keys.Length];
        for (int k = 0; k < keys.Length; k++)
        {
            sorted[k] = IsSorted(source, keys[k]);
            ColumnShape key = keys[k];
            bounds[k] = !key.Integral || key.Column.FieldPath.Length != 1 || key.Field is VariantFieldExpr
                ? null
                : source.Statistics is { } known ? await known.BoundsAsync(key, cancellationToken).ConfigureAwait(false) : null;
        }

        return new KeyFacts(sorted, bounds, source.Statistics?.RowBound ?? -1);
    }

    /// <summary>What the statistics say of each column of a key: whether it is sorted, and what bounds it.</summary>
    internal static KeyFacts Facts(ScanSource source, ColumnShape[] keys)
    {
        bool[] sorted = new bool[keys.Length];
        KeyBounds?[] bounds = new KeyBounds?[keys.Length];
        for (int k = 0; k < keys.Length; k++)
        {
            sorted[k] = IsSorted(source, keys[k]);
            bounds[k] = Bounds(source, keys[k]);
        }

        return new KeyFacts(sorted, bounds, source.Statistics?.RowBound ?? -1);
    }

    /// <summary>
    /// The smallest and the largest value of an integer column of a key, or of a decimal one read as its
    /// unscaled integers, as the source bounds them without a read: a file's statistics, a dataset's
    /// summaries in hand; what bounds a table of its groups (<see cref="FixedKeys{TValue}"/>).
    /// </summary>
    /// <remarks>A variant's path has none: the variant column's statistics describe the column, not a path in it.</remarks>
    internal static KeyBounds? Bounds(ScanSource source, ColumnShape key) =>
        !key.Integral || key.Column.FieldPath.Length != 1 || key.Field is VariantFieldExpr ? null : source.Statistics?.Bounds(key);

    /// <summary>The smallest and the largest value of an integer column of a key, when <paramref name="file"/>'s statistics hold them exactly.</summary>
    internal static KeyBounds? FileBounds(VortexFile file, ColumnShape key)
    {
        if (key.Kind != StorageKind.Primitive || !key.PType.IsInteger() || !file.HasFileStatistics || key.Field is VariantFieldExpr
            || key.Column.FieldPath.Length != 1 || !file.Schema.RootIsStruct || key.Column.FieldPath[0] >= file.Statistics.Count)
        {
            return null;
        }

        FieldStatistics statistics = file.Statistics[key.Column.FieldPath[0]];
        return key.PType switch
        {
            PType.I8 => Bounds<sbyte>(statistics),
            PType.I16 => Bounds<short>(statistics),
            PType.I32 => Bounds<int>(statistics),
            PType.I64 => Bounds<long>(statistics),
            PType.U8 => Bounds<byte>(statistics),
            PType.U16 => Bounds<ushort>(statistics),
            PType.U32 => Bounds<uint>(statistics),
            _ => Bounds<ulong>(statistics),
        };
    }

    /// <summary>The statistics' extremes, read as the column's own type and widened; an unsigned one past the longs saturated, which no table takes.</summary>
    private static KeyBounds? Bounds<T>(FieldStatistics statistics)
        where T : System.Numerics.IBinaryInteger<T> =>
        statistics.TryGetMin(out T min) && statistics.TryGetMax(out T max) ? new KeyBounds(long.CreateSaturating(min), long.CreateSaturating(max)) : null;

    /// <summary>The lanes a pass may take: the scan's own degree, or its session's.</summary>
    private static int Degree(ScanSource source, ScanSpec spec) =>
        source.Session.DegreeOf(spec.Options.DegreeOfParallelism);

    /// <summary>
    /// The ranges of rows a queue hands its lanes, the largest first: a quarter of a lane's share of
    /// the live rows each, then, once half of them are handed out, a share of what is left that
    /// shrinks down to a block, each cut at the plan's boundaries, a dead block joining the range
    /// before it. Null when the pass runs as one range: a degree of one, a take by position, a
    /// source that is not a file, or live rows too few for two blocks.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The shares are <see cref="LaneCuts"/>'s, which every source cuts its rows by.
    /// </para>
    /// <para>
    /// A range ends where a chunk does, so that no chunk is read twice, and the last ranges shrink
    /// down to a chunk. Cut at a block's end instead, a file read in place balanced its lanes to
    /// within 2 to 15 %, but each range a lane took cost it 0.1 to 0.6 ms more than its rows at
    /// fourteen lanes, for reasons not isolated: no faster on a group by of a million keys, slower
    /// by up to a fifth at a thousand.
    /// </para>
    /// <para>
    /// The live rows are the mask's when the pass has one, so that a filter keeping a few contiguous
    /// blocks shares them among the lanes rather than leaving them to the one whose rows hold them.
    /// </para>
    /// </remarks>
    internal static RowRange[]? Ranges(ScanSource source, ScanSpec spec, int degree)
    {
        if (degree <= 1 || spec.Take is not null || spec.MatchesNothing || source is not FileScanSource file)
        {
            return null;
        }

        LayoutTree tree = file.File.LayoutTree;
        RowRange whole = new RowRange(0, tree.Root.RowCount);
        RowRange rows = spec.Rows is { } asked ? asked.Intersect(whole) : whole;
        long blockRows = SplitPlan.NaturalBatchRows(tree);
        if (rows.IsEmpty || blockRows <= 0)
        {
            return null;
        }

        FieldMask mask = spec.Projection ?? FieldMask.All;
        SplitPlan plan = SplitPlan.Compute(tree, rows, in mask, blockRows);
        BlockMask? live = spec.Analysis?.Live;
        long alive = Live(live, rows);
        if (alive < 2 * blockRows)
        {
            return null;
        }

        LaneCuts cuts = new LaneCuts(rows, alive, degree, blockRows);
        long previous = rows.Start;
        for (int b = 0; b < plan.BoundaryCount; b++)
        {
            long at = plan.BoundaryAt(b);
            if (at <= previous || at >= rows.End)
            {
                continue;
            }

            cuts.Boundary(at, Live(live, new RowRange(previous, at)));
            previous = at;
        }

        return cuts.Finish(Live(live, new RowRange(previous, rows.End)));
    }

    /// <summary>The live rows of <paramref name="rows"/>: every one without a mask.</summary>
    private static long Live(BlockMask? live, RowRange rows)
    {
        if (live is null)
        {
            return rows.Length;
        }

        long count = 0;
        int first = (int)(rows.Start / live.BlockRows);
        int last = (int)((rows.End - 1) / live.BlockRows);
        for (int block = first; block <= last && block < live.BlockCount; block++)
        {
            if (live.IsLive(block))
            {
                count += live.BlockRange(block).Intersect(rows).Length;
            }
        }

        return count;
    }

    /// <summary>
    /// The rows of a pass that streams cut at the plan's boundaries into ranges that double from a
    /// block up to a quarter of a lane's share, or null when it runs as one stream: a degree of
    /// one, a take by position, a source that is not a file, rows of one range. The first range
    /// answers after a block; the later ones are long enough for their merge to cost little against
    /// their rows.
    /// </summary>
    internal static RowRange[]? StreamingRanges(ScanSource source, ScanSpec spec, int degree)
    {
        if (degree <= 1 || spec.Take is not null || spec.MatchesNothing || source is not FileScanSource file)
        {
            return null;
        }

        LayoutTree tree = file.File.LayoutTree;
        RowRange whole = new RowRange(0, tree.Root.RowCount);
        RowRange rows = spec.Rows is { } asked ? asked.Intersect(whole) : whole;
        long blockRows = SplitPlan.NaturalBatchRows(tree);
        if (rows.IsEmpty || blockRows <= 0)
        {
            return null;
        }

        FieldMask mask = spec.Projection ?? FieldMask.All;
        SplitPlan plan = SplitPlan.Compute(tree, rows, in mask, blockRows);
        long most = Math.Max(blockRows, rows.Length / (degree * 4L));
        List<RowRange> parts = [];
        long start = rows.Start;
        long target = blockRows;
        for (int b = 0; b < plan.BoundaryCount; b++)
        {
            long at = plan.BoundaryAt(b);
            if (at > start && at < rows.End && at - start >= target)
            {
                parts.Add(new RowRange(start, at));
                start = at;
                target = Math.Min(target * 2, most);
            }
        }

        parts.Add(new RowRange(start, rows.End));
        return parts.Count > 1 ? [.. parts] : null;
    }

    internal static async Task RunPartitionAsync(ScanSource source, ScanSpec spec, ScanCounters metrics, AggregationPartition partition, CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        await foreach (RecordBatch batch in source.Rows.BatchesAsync(spec, metrics).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            // Under pressure, a lane turns to the core between two batches, and one whose
            // rows the core could not take waits for the next table given back: on tasks, never a thread.
            // Its first batch may show the key scattered, before it is folded.
            partition.Judge(batch);
            if (partition.MustTurn(batch.SelectedRows))
            {
                await partition.TurnAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (partition.MustSpill(batch.RowCount))
            {
                await partition.SpillAloneAsync(cancellationToken).ConfigureAwait(false);
            }

            if (partition.FoldsWhole(batch.SelectedRows))
            {
                partition.Process(batch);
                partition.Step?.GiveBackAhead();
            }
            else
            {
                await partition.ProcessInPartsAsync(batch, cancellationToken).ConfigureAwait(false);
            }

            if (partition.Behind)
            {
                await partition.CatchUpAsync(cancellationToken).ConfigureAwait(false);
            }

            partition.Crew?.Grow();
            if (partition.Step is { MustStandAside: true } step)
            {
                await step.StandAsideAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        partition.RangeEnded(start);
    }

    /// <summary>What the partitions did, gathered once they have merged into the first: the plan's last run.</summary>
    /// <summary>The run's counts, gathered once the merge is done: the lanes' groups are all alive then, with the merge's own.</summary>
    private static AggregationRun Gathered(AggregationPartition[] partitions, long mergeTicks, int mergeParts, long merged)
    {
        AggregationRun.Lane[] lanes = new AggregationRun.Lane[partitions.Length];
        long state = merged;
        for (int p = 0; p < lanes.Length; p++)
        {
            AggregationPartition partition = partitions[p];
            (long arrays, long bytes, long copied) = partition.Growth;
            lanes[p] = new AggregationRun.Lane(partition.ActiveTicks, partition.Ranges, partition.GroupsAtEnd, partition.RowsFolded, arrays, bytes, copied);
            state += partition.Footprint;
        }

        return new AggregationRun(lanes, mergeTicks, mergeParts, state);
    }

    /// <summary>
    /// Runs the ranges on a worker per partition, each taking the next range of the queue as it
    /// finishes one and folding it into its partition: a lane on a slow core takes fewer, and no
    /// lane waits on the others while ranges are left. With <paramref name="fan"/>, lane i takes its
    /// first range i / N of the way through the queue, then the queue's next ones as they come, those a
    /// lane took already left out: the lanes judge their key on rows from across the source rather than
    /// all on its first rows, which a key whose cardinality changes as the rows go misleads together.
    /// </summary>
    private static async Task RunQueueAsync(
        ScanSource source, ScanSpec spec, ScanCounters metrics, AggregationPartition[] partitions, RowRange[] ranges, ZoneSettling? settling,
        bool fan, int ahead, LaneRetirement? retirement, CancellationToken cancellationToken)
    {
        using CancellationTokenSource failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = failed.Token;

        // The degree is the parallelism: a partition already runs on the pool, and decoding ahead
        // inside each one would put twice the degree's lanes on it. Its reads go ahead of its decode
        // instead, on a source whose read is a round trip: the splits its admission granted.
        // The splits the lanes were granted together go to those that read rows: lanes that answer a dataset's objects
        // from their synopses read none, and two lanes left reading rows among sixteen waited on each of their reads.
        // As many in flight as the lanes were granted, ReadAheadTotal a lane at most.
        // A lane whose ranges are all read gives its share to those still reading: the last long range of a pass read two
        // splits at a time while the others' lay idle.
        int readers = Math.Clamp(ranges.Length, 1, partitions.Length);
        int shared = ahead > 0 ? Math.Max(ahead, Math.Min(ReadAheadTotal, ahead * partitions.Length / readers)) : ahead;
        using ReadAheadPool? pool = shared > 0 && partitions.Length > 1 ? ReadAheadPool.Lend(partitions.Length) : null;
        ScanSpec lane = spec with { Options = spec.Options with { DegreeOfParallelism = 1, Prefetch = 0 }, ReadAhead = ReadAheadPool.Carry(shared, pool) };
        int[] next = [-1];

        // The partitions that read: the first on the caller's flow, which is one of the degree, and each other on a lane of the
        // session's it holds while it reads: as many as are free now, and one more as another goes free, while ranges are left
        // to take and there is room for its table beside the others'. A question and a job together never compute past the
        // session's degree: each partition ran on a task of the pool the degree did not count. A partition no lane came for
        // reads nothing, and ends empty for the merge.
        int running = 1;
        int[]? taken = null;
        QueryMemory? memory = partitions[0].Memory;
        using Execution.GrowingLanes crew = new Execution.GrowingLanes(
            source.Session.Lanes, partitions.Length, ReadAsync,
            () => Volatile.Read(ref next[0]) + 1 < ranges.Length && memory is null or { LineIsEmpty: true, IsShort: false });
        running = crew.Enter();
        metrics.NoteLanes(running);

        // The last lane that runs never retires: a partition without a lane, counted among those that take ranges, would let
        // every one that has a lane retire, and the ranges left in the queue read by none.
        retirement?.Begin(running);

        // The ranges the fan's first ranges took, each its lane's before any lane starts, which the queue
        // passes over: a lane that started first would take another's from the queue. Null without a fan.
        taken = fan ? new int[ranges.Length] : null;
        for (int p = 0; taken is not null && p < running; p++)
        {
            taken[(int)((long)p * ranges.Length / running)] = 1;
        }

        // What the ranges read, opened ahead by the source in the order the lanes take them, the fan's first ranges first: the
        // lanes' opens were as many at once as the lanes, each an object's round trips one after the other.
        IAsyncDisposable? opened = source.Tasks?.OpenAhead(spec, taken is null ? ranges : FanOrder(ranges, taken), metrics, token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable openedEnds = (opened ?? NoneOpened.Instance).ConfigureAwait(false);

        // The segments of one file's ranges, read ahead for all the lanes together: as many windows of rows as the splits they
        // were granted, wherever the lanes come to next.
        SegmentsAhead? reads = pool is null ? null : ReadsAhead(source, spec, taken is null ? ranges : FanOrder(ranges, taken), running, ahead * partitions.Length, token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable readsEnd = ((IAsyncDisposable?)reads ?? NoneOpened.Instance).ConfigureAwait(false);
        if (pool is not null)
        {
            pool.Reads = reads;
        }

        for (int p = 0; p < partitions.Length; p++)
        {
            partitions[p].Crew = crew;
            if (p >= running)
            {
                partitions[p].Unread();
                pool?.Finished(shared);
            }
        }

        async Task ReadAsync(int p)
        {
            AggregationPartition partition = partitions[p];
            if (p >= running)
            {
                partition.Joins();
                retirement?.Joined();
                pool?.Began(shared);
                metrics.NoteLanes(p + 1);
            }

            using AggregationPartition.Reading reading = partition.Reads();
            try
            {
                if (taken is not null && p < running)
                {
                    int first = (int)((long)p * ranges.Length / running);
                    partition.Piece = first;
                    await RunPartitionAsync(source, lane with { Rows = ranges[first] }, metrics, partition, token).ConfigureAwait(false);
                }

                // A lane that retired under pressure takes no more ranges past its own, the others
                // taking them with the memory its table gave back.
                int at;
                while (!partition.Retiring && (at = Interlocked.Increment(ref next[0])) < ranges.Length)
                {
                    if (taken is not null && Interlocked.Exchange(ref taken[at], 1) != 0)
                    {
                        continue;
                    }

                    if (settling is not null)
                    {
                        partition.Settle(settling, ranges[at]);
                    }

                    partition.Piece = at;
                    await RunPartitionAsync(source, lane with { Rows = ranges[at] }, metrics, partition, token).ConfigureAwait(false);
                }

                pool?.Finished(shared);
                await EndAsync(partition).ConfigureAwait(false);
            }
            catch
            {
                // One lane's failure stops the others rather than letting them read to the end.
                await failed.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        async ValueTask EndAsync(AggregationPartition partition)
        {
            // The lanes that number one span whole are merged number by number, the values no row met among them
            // (MergeSpansAsync); any other drops them now.
            if (!partition.HoldsSpan || partition.Retiring)
            {
                partition.DropUnmet();
            }

            if (partition.Retiring)
            {
                await partition.RetireAsync(token).ConfigureAwait(false);
            }

            await partition.EndedAsync(token).ConfigureAwait(false);
        }

        // The caller's lane first, then the others': what it held goes to other work while it waits for them.
        await crew.BeginAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Execution.HeldLane.AwaitAsync(new ValueTask(crew.EndedAsync())).ConfigureAwait(false);

        // The partitions no lane came for end last, empty, on the caller.
        for (int p = crew.Count; p < partitions.Length; p++)
        {
            using AggregationPartition.Reading reading = partitions[p].Reads();
            await EndAsync(partitions[p]).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The segments <paramref name="lanes"/> lanes at once ask for as they read <paramref name="ranges"/> of
    /// <paramref name="spec"/>, in that order, read ahead for all of them, <paramref name="places"/> windows of rows at most
    /// (<see cref="SegmentsAhead"/>); null for a source of several files, which opens each as its rows come, for a source whose
    /// read is no round trip, and while the blocks the filter leaves are not known, which each lane then finds for its own rows.
    /// </summary>
    internal static SegmentsAhead? ReadsAhead(ScanSource source, ScanSpec spec, RowRange[] ranges, int lanes, int places, CancellationToken cancellationToken) =>
        places > 0 && source is FileScanSource file && spec is { MatchesNothing: false, Take: null, OrderPath: null, Backward: false }
            && (spec.Filter is null || spec.Analysis is not null || !spec.Options.UseStatistics)
            ? file.Builder(spec, new ScanCounters()).ReadsAhead(ranges, lanes, places, spec.Analysis?.Live, pool: null, cancellationToken)
            : null;

    /// <summary>The opens ahead of a source that opens none.</summary>
    private sealed class NoneOpened : IAsyncDisposable
    {
        internal static readonly NoneOpened Instance = new NoneOpened();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The order a fan's lanes take <paramref name="ranges"/> in: the first ranges <paramref name="taken"/> marks, then the queue's others.</summary>
    private static RowRange[] FanOrder(RowRange[] ranges, int[] taken)
    {
        RowRange[] order = new RowRange[ranges.Length];
        int at = 0;
        for (int r = 0; r < ranges.Length; r++)
        {
            if (taken[r] != 0)
            {
                order[at++] = ranges[r];
            }
        }

        for (int r = 0; r < ranges.Length; r++)
        {
            if (taken[r] == 0)
            {
                order[at++] = ranges[r];
            }
        }

        return order;
    }
}
