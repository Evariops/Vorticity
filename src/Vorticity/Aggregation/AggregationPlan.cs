using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.Intrinsics.X86;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Paging;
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

    /// <summary>
    /// Whether the groups of few rows may be forgotten, of a plan that counts the rows of each and nothing else: a lane's table then
    /// holds <see cref="FrequentGroups"/> of them, or as many again before it is cut, and the counts are of some rows less than
    /// there were (<see cref="LastLessened"/>).
    /// </summary>
    internal bool KeepsFrequent { get; set; }

    /// <summary>The groups a table keeps when it forgets those of few rows: as many as a private cache holds, met again and again.</summary>
    internal const int FrequentGroups = 16_384;

    /// <summary>The most rows any count of the last run lacks, and a group forgotten had: those each lane took off, summed.</summary>
    internal long LastLessened => Atomic.Read(ref _lessened);

    /// <summary>The rows the last run took off its counts, all the groups' together.</summary>
    internal long LastForgotten => Atomic.Read(ref _forgotten);

    private long _lessened;
    private long _forgotten;

    /// <summary>A lane took <paramref name="each"/> rows at most off each of its groups, <paramref name="rows"/> in all.</summary>
    internal void Lessened(long each, long rows)
    {
        Atomic.Add(ref _lessened, each);
        Atomic.Add(ref _forgotten, rows);
    }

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
        Atomic.Exchange(ref _lessened, 0);
        Atomic.Exchange(ref _forgotten, 0);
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
    internal GroupMetrics? Metrics() => LastRun is not { } run ? null : new GroupMetrics(
        LastGroups,
        PeakGroups,
        LastPeakBytes,
        run.Lanes.Length,
        run.MergeParts,
        LastSpilledBytes,
        LastKeyBlocks.ByRange,
        LastKeyBlocks.ByCode,
        LastKeyBlocks.Hashed,
        Stopwatch.GetElapsedTime(0, LastFirstBatchTicks));

    /// <summary>The bytes of pages the plan's last run wrote to the scratch.</summary>
    internal long LastSpilledBytes { get; set; }

    /// <summary>What the plan's last run held and wrote, taken from <paramref name="work"/> as it ends.</summary>
    internal void Ended(Work work)
    {
        LastPeakBytes = Math.Max(LastPeakBytes, work.Peak);
        LastSpilledBytes += work.WrittenBytes;
    }

    /// <summary>Called with the lanes' partitions once made, before the pass: what a test watches their tables by. Null but in tests.</summary>
    internal Action<AggregationPartition[]>? Watch { get; set; }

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
    /// is read ahead, the cache of the lane's cluster, <see cref="AloneCacheBytes"/>; on x64, where it is
    /// prefetched, the private cache of a core, a mebibyte on current ones. Measured on Zen 4 at one lane, keys at a stride
    /// prefetched took ×0.90 for 10⁵ of them (a table of 2.7 MB) and ×1.13 for 10⁴ (0.3 MB); at 32 lanes, prefetched past
    /// <see cref="LaneCacheBytes"/> as now, every table read ahead took ×1.01 to ×1.03.
    /// </summary>
    internal static long AloneReadAheadBytes => Sse.IsSupported ? 1L << 20 : AloneCacheBytes;

    /// <summary>The cache a lane alone has to itself: the last level of current cores, or their cluster's.</summary>
    private const long AloneCacheBytes = 8L * 1024 * 1024;

    /// <summary>The share of a private cache a lane's table gets beside what the lane decodes, one of several.</summary>
    internal const long LaneCacheBytes = 768 * 1024;

    private long _peakGroups;

    /// <summary>The most groups the plan's last run held at once (<see cref="AggregationQuery.PeakGroups"/>).</summary>
    internal long PeakGroups => Atomic.Read(ref _peakGroups);

    /// <summary>A run begins: it has held no group yet.</summary>
    internal void HoldsNoGroup()
    {
        Atomic.Write(ref _peakGroups, 0);
        LastPeakBytes = 0;
        LastSpilledBytes = 0;
    }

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
    /// Whether the groups of a query come in an order shuffled the same way for a process: on in the
    /// repository's tests, so that none relies on the order the engine happens to give groups no
    /// <c>OrderBy</c> sorts.
    /// </summary>
    internal static bool ShuffledOrder { get; set; }

    /// <summary>
    /// The groups a chunk of a top-k ranks at least (<see cref="GroupSelection.TopChunk"/>): fewer only in the tests, so that
    /// a few thousand groups rank in chunks.
    /// </summary>
    internal int TopChunkGroups { get; set; } = GroupSelection.TopChunk;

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

    /// <summary>
    /// Whether a lane's key numbered by value over a span whose groups fit the private cache numbers it
    /// whole (<see cref="GroupKeys.NumberWhole"/>): false to number values as they first come, the switch
    /// the tests compare them with.
    /// </summary>
    internal bool NumberWhole { get; set; } = true;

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
    internal GroupKeys CreateKeys(bool sorted, KeyFacts? facts = null, TableArrays? account = null) => Keys.Length switch
    {
        1 => Single(Keys[0], sorted, sorted ? null : facts?.Bounds[0], ProbeAhead, facts?.Rows ?? -1, account, ReadAheadBytes),
        2 or 3 or 4 when Raw(facts) is { } layout => layout.Bits <= 64 ? new RawKeys<ulong>(layout, account: account) : new RawKeys<UInt128>(layout, account: account),
        2 => new PackedKeys<ulong>(Keys, facts, account: account),
        3 or 4 => new PackedKeys<UInt128>(Keys, facts, account: account),
        <= 8 when Tuples && (_tuples ??= TupleLayout.Of(Keys)) is { } layout => new TupleKeys(layout, ProbeAhead, account),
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

    private TupleLayout? _tuples;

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

/// <summary>What the last run of a plan did, lane by lane.</summary>
/// <param name="Lanes">The lanes of its pass.</param>
/// <param name="MergeTicks">The time from the last row read to the last group merged, in <see cref="Stopwatch"/> ticks.</param>
/// <param name="MergeParts">The packets the lanes' groups were merged in, side by side; none when one table took the others'.</param>
/// <param name="StateBytes">What the lanes' tables held at the end of the pass.</param>
internal sealed record AggregationRun(AggregationRun.Lane[] Lanes, long MergeTicks, int MergeParts, long StateBytes)
{
    /// <summary>The groups the merge put into another table.</summary>
    internal long MergeEntries { get; init; }

    /// <summary>Whether the lanes folded their rows into one table a run of values (<see cref="RunTables"/>).</summary>
    internal bool IsTogether { get; init; }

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
