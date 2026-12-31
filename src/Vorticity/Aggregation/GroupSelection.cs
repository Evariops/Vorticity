using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The groups a query delivers, in order, once its pass has run: its operators on groups applied
/// in the order written to the groups the pass found.
/// </summary>
internal static class GroupSelection
{
    /// <summary>The groups a filter evaluates at once: their results' columns stay in the cache.</summary>
    private const int Window = 4_096;

    /// <summary>The first of <paramref name="operators"/> that reads a column of a chosen row; their number when none does.</summary>
    internal static int ChosenReader(GroupOperator[] operators)
    {
        for (int o = 0; o < operators.Length; o++)
        {
            bool reads = operators[o] switch
            {
                GroupFilter filter => Array.Exists(filter.Fields, field => field.Result is IChosenColumn),
                GroupOrder order => Array.Exists(order.Keys, key => key.Field.Result is IChosenColumn),
                _ => false,
            };
            if (reads)
            {
                return o;
            }
        }

        return operators.Length;
    }

    /// <summary>The first of <paramref name="operators"/> that reads a growth (<see cref="AggregateKind.Increase"/>); their number when none does.</summary>
    internal static int GrowthReader(GroupOperator[] operators)
    {
        for (int o = 0; o < operators.Length; o++)
        {
            bool reads = operators[o] switch
            {
                GroupFilter filter => Array.Exists(filter.Fields, field => field.Result is IAggregateNode { Kind: AggregateKind.Increase }),
                GroupOrder order => Array.Exists(order.Keys, key => key.Field.Result is IAggregateNode { Kind: AggregateKind.Increase }),
                _ => false,
            };
            if (reads)
            {
                return o;
            }
        }

        return operators.Length;
    }

    /// <summary>
    /// The groups the query gives, in order: its operators applied to the groups of <paramref name="outcome"/>, the columns of
    /// the chosen rows read for the groups left before the first operator that reads one, or else left to whoever builds the
    /// groups' batches. The growths are settled the same way: for the groups left before the first operator that reads one,
    /// or else for the groups given.
    /// </summary>
    /// <param name="query">The query, whose operators and window apply.</param>
    /// <param name="outcome">The groups and their states, and the room they are read in.</param>
    /// <param name="spec">The query's scan, which the chosen rows are read from.</param>
    /// <param name="windows">
    /// What the windows have left, which these groups are counted in; null when the result's window does not fall on them, a
    /// part of a result, whose reader cuts it over every part.
    /// </param>
    /// <param name="until">The operators applied, the first ones: those before the order alone, on a part of a result sorted whole.</param>
    /// <param name="cancellationToken">Cancels the operators and the reads.</param>
    /// <exception cref="VortexMemoryException">The memory will never have room for what an operator reads beside the groups.</exception>
    internal static async ValueTask<(Block<int> Groups, int Count)> ApplyAsync(
        AggregationQuery query, AggregationOutcome outcome, ScanSpec spec, WindowsLeft? windows, int until, CancellationToken cancellationToken)
    {
        int degree = query.Session.DegreeOf(spec.Options.DegreeOfParallelism);
        (Block<int> groups, int count) = (outcome.Order, outcome.Count);
        int done = 0;
        bool isWindowed = windows is not null;
        windows ??= new WindowsLeft(query);

        // The growths settled for the groups the first operator that reads one is given, or else for those delivered.
        bool growing = query.Plan.Ordered;
        int grower = growing ? Math.Min(query.GrowthReader, until) : until;
        if (growing && grower < until)
        {
            (groups, count) = await OperatorsAsync(query, outcome, windows, 0, grower, groups, count, degree, cancellationToken).ConfigureAwait(false);
            await SettleAsync(query, outcome, spec, new BlockSlice<int>(groups, 0, count), cancellationToken).ConfigureAwait(false);
            done = grower;
        }

        int reader = query.Plan.Chosen.Length > 0 ? Math.Clamp(query.ChosenReader, done, until) : until;
        (groups, count) = await OperatorsAsync(query, outcome, windows, done, reader, groups, count, degree, cancellationToken).ConfigureAwait(false);
        if (growing && grower == until)
        {
            // Only the groups of the window are settled, unless an operator left still reads the chosen rows of every group,
            // or the window falls on every part's groups together.
            bool all = reader < until || !isWindowed;
            int first = all ? 0 : (int)Math.Min(windows.SkipAt(query.Operators.Length), count);
            int last = all ? count : (int)Math.Min(count, windows.ReachAt(query.Operators.Length));
            await SettleAsync(query, outcome, spec, new BlockSlice<int>(groups, first, last - first), cancellationToken).ConfigureAwait(false);
        }

        if (reader == until)
        {
            return (groups, count);
        }

        await ReadChosenAsync(query, outcome, spec, new BlockSlice<int>(groups, 0, count), cancellationToken).ConfigureAwait(false);
        outcome.ChosenRead = true;
        return await OperatorsAsync(query, outcome, windows, reader, until, groups, count, degree, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the columns of the rows <paramref name="groups"/> chose, every one.</summary>
    private static async ValueTask ReadChosenAsync(AggregationQuery query, AggregationOutcome outcome, ScanSpec spec, BlockSlice<int> groups, CancellationToken cancellationToken) =>
        _ = await outcome.Room!.DoAsync(
            async token =>
            {
                outcome.LetChosen();
                await ChosenFetch.FetchAsync(outcome, query.Host.Source, spec, query.Host.Counters, groups, token).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);

    /// <summary>Settles the growths of <paramref name="groups"/>, whose rows may be read again.</summary>
    internal static ValueTask SettleAsync(AggregationQuery query, AggregationOutcome outcome, ScanSpec spec, BlockSlice<int> groups, CancellationToken cancellationToken) =>
        query.Plan.Ordered ? GrowthReads.SettleAsync(outcome, query.Host.Source, spec, query.Host.Counters, groups, cancellationToken) : default;

    /// <summary>
    /// The groups after the operators <paramref name="start"/> to <paramref name="end"/>, each given those the one before it
    /// left. What an operator leaves lies in a block the outcome holds.
    /// </summary>
    private static async ValueTask<(Block<int> Groups, int Count)> OperatorsAsync(
        AggregationQuery query, AggregationOutcome outcome, WindowsLeft windows, int start, int end, Block<int> groups, int count, int degree, CancellationToken cancellationToken)
    {
        GroupOperator[] operators = query.Operators;
        for (int o = start; o < end; o++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (Block<int> given, int all) = (groups, count);
            switch (operators[o])
            {
                case GroupFilter filter:
                    (groups, count) = await outcome.Room!.DoAsync(
                        static on => Filter(on.Query, on.Outcome, on.At, on.Filter, on.Groups, on.Count, on.Token),
                        (Query: query, Outcome: outcome, At: o, Filter: filter, Groups: given, Count: all, Token: cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                    outcome.HoldOperated(groups);
                    break;
                case GroupOrder order when windows.InKeyOrder && order.Keys.Length == 1 && !order.Keys[0].Descending:
                    break;
                case GroupOrder order:
                {
                    // An order followed by a window ranks only the groups the window can keep.
                    long keep = windows.ReachAt(o + 1);
                    (groups, count) = await RankAsync(query, outcome, order, given, all, keep, degree, cancellationToken).ConfigureAwait(false);
                    outcome.HoldOperated(groups);
                    break;
                }

                case GroupWindow:
                {
                    (int from, int to) = windows.Cut(o, all);
                    groups = await outcome.Room!.DoAsync(
                        static on => Copied(on.Outcome.Account, on.Groups.AsSpan(on.From, on.Count)),
                        (Outcome: outcome, Groups: given, From: from, Count: to - from),
                        cancellationToken).ConfigureAwait(false);
                    count = to - from;
                    outcome.HoldOperated(groups);
                    break;
                }

                default:
                    throw new InvalidOperationException($"An operator on groups of kind {operators[o].GetType().Name} is not known.");
            }
        }

        return (groups, count);
    }

    /// <summary>
    /// The first <paramref name="keep"/> of <paramref name="groups"/> in <paramref name="order"/>, in a block the outcome
    /// holds: what a part of a result gives of its groups when an order over every part is to follow.
    /// </summary>
    internal static async ValueTask<(Block<int> Groups, int Count)> OrderAsync(
        AggregationQuery query, AggregationOutcome outcome, GroupOrder order, Block<int> groups, int count, long keep, CancellationToken cancellationToken)
    {
        (Block<int> ranked, int kept) = await RankAsync(query, outcome, order, groups, count, keep, degree: 1, cancellationToken).ConfigureAwait(false);
        outcome.HoldOperated(ranked);
        return (ranked, kept);
    }

    /// <summary>The groups in order, the first <paramref name="keep"/> of them: a few of many, chunk by chunk at once.</summary>
    private static ValueTask<(Block<int> Groups, int Count)> RankAsync(
        AggregationQuery query, AggregationOutcome outcome, GroupOrder order, Block<int> groups, int count, long keep, int degree, CancellationToken cancellationToken)
    {
        int chunks = TopChunks(query, outcome, order, count, keep, degree);
        query.Plan.LastTopChunks = chunks;
        return chunks > 1
            ? outcome.Room!.DoAsync(token => TopInChunksAsync(query, outcome, order, groups, count, (int)keep, chunks, token), cancellationToken)
            : outcome.Room!.DoAsync(() => InOrder(query, outcome, order, groups, count, keep, cancellationToken), cancellationToken);
    }

    /// <summary>A copy of <paramref name="groups"/> in a block of the pool; none for none.</summary>
    private static Block<int> Copied(MemoryAccount account, ReadOnlySpan<int> groups)
    {
        if (groups.IsEmpty)
        {
            return default;
        }

        Block<int> copied = Blocks.Rent<int>(account, groups.Length);
        groups.CopyTo(copied);
        return copied;
    }

    /// <summary>
    /// The groups a chunk of a top-k ranks at least: fewer, its task costs more than it shares. The plan's
    /// <see cref="AggregationPlan.TopChunkGroups"/>, fewer only where a test ranks a few groups in chunks.
    /// </summary>
    internal const int TopChunk = 65_536;

    /// <summary>
    /// The chunks a top-k of <paramref name="keep"/> among <paramref name="count"/> groups ranks on tasks
    /// of their own, up to <paramref name="degree"/>, each of <see cref="TopChunk"/> groups and sixteen
    /// times its k at least; one, ranking them all at once, when the groups are too few, or when the
    /// ranking would build a column, which the chunks would share, rather than read the results it
    /// orders by into arrays and break its ties on the groups' index.
    /// </summary>
    private static int TopChunks(AggregationQuery query, AggregationOutcome outcome, GroupOrder order, int count, long keep, int degree)
    {
        if (!query.Plan.TopInChunks || keep <= 0 || keep >= count)
        {
            return 1;
        }

        int chunks = (int)Math.Clamp(Math.Min(count / query.Plan.TopChunkGroups, count / (16 * keep)), 1, Math.Max(1, degree));
        return chunks > 1 && RanksApart(query, outcome, order) ? chunks : 1;
    }

    /// <summary>
    /// Whether several rankings of groups by <paramref name="order"/> may run at once: each reads the results it orders by
    /// into arrays of its own and breaks its ties on the groups' index, and none builds a column, which they would share.
    /// </summary>
    internal static bool RanksApart(AggregationQuery query, AggregationOutcome outcome, GroupOrder order)
    {
        if (order.Keys.Length == 0 || outcome.Keys is not { } index)
        {
            return false;
        }

        for (int k = 0; k < query.Keys.Length; k++)
        {
            if (!index.Orders(k))
            {
                return false;
            }
        }

        foreach (OrderKey key in order.Keys)
        {
            if (!key.Field.Column(query.Keys).ReadsOrder)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The first <paramref name="keep"/> of many groups in the order's order:
    /// the groups cut into <paramref name="chunks"/>, each chunk's first <paramref name="keep"/> ranked on
    /// a task of its own, the results it orders by read into arrays the chunk's size, then those
    /// candidates ranked once. Every group of the first k is among the first k of its chunk, ties broken
    /// by the key in both: the groups and their order are those of one ranking.
    /// </summary>
    private static async ValueTask<(Block<int> Groups, int Count)> TopInChunksAsync(
        AggregationQuery query, AggregationOutcome outcome, GroupOrder order, Block<int> groups, int count, int keep, int chunks, CancellationToken cancellationToken)
    {
        int size = (count + chunks - 1) / chunks;
        (Block<int> Groups, int Count)[] ranking = new (Block<int> Groups, int Count)[chunks];

        // Each chunk ranked on a lane of the session's, the caller's among them: the chunks are as many as the degree at most.
        try
        {
            await Execution.Lanes.ForAsync(
                query.Session.Lanes, chunks, chunks,
                c =>
                {
                    int first = c * size;
                    ranking[c] = TopOfChunk(query, outcome, order, groups, first, Math.Min(size, count - first), keep, cancellationToken);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            foreach ((Block<int> kept, _) in ranking)
            {
                Blocks.Return(outcome.Account, kept);
            }

            throw;
        }

        int candidates = 0;
        foreach ((_, int n) in ranking)
        {
            candidates += n;
        }

        Block<int> best = default;
        try
        {
            best = Blocks.Rent<int>(outcome.Account, candidates);
            int at = 0;
            foreach ((Block<int> kept, int n) in ranking)
            {
                kept.AsSpan(0, n).CopyTo(best.AsSpan(at));
                at += n;
            }

            return InOrder(query, outcome, order, best, candidates, keep, cancellationToken);
        }
        finally
        {
            Blocks.Return(outcome.Account, best);
            foreach ((Block<int> kept, _) in ranking)
            {
                Blocks.Return(outcome.Account, kept);
            }
        }
    }

    /// <summary>The first <paramref name="keep"/> of a chunk of <paramref name="groups"/>, in order, its groups in a block of the pool while it ranks.</summary>
    private static (Block<int> Groups, int Count) TopOfChunk(
        AggregationQuery query, AggregationOutcome outcome, GroupOrder order, Block<int> groups, int first, int length, int keep, CancellationToken cancellationToken)
    {
        Block<int> chunk = Blocks.Rent<int>(outcome.Account, length);
        try
        {
            groups.AsSpan(first, length).CopyTo(chunk);
            return InOrder(query, outcome, order, chunk, length, keep, cancellationToken);
        }
        finally
        {
            Blocks.Return(outcome.Account, chunk);
        }
    }

    /// <summary>
    /// The groups in the order's order, the first <paramref name="keep"/> at most. The results it
    /// reads are read into arrays of the pool when they are numbers, built into columns otherwise;
    /// the key, which breaks every tie, is read from the groups' index where it orders the keys as
    /// their column would, built otherwise.
    /// </summary>
    /// <remarks>
    /// A top-k ranks on the order's own columns first: what they put before the k-th group needs no
    /// tie-break, and the groups tied with it are ranked by the key alone. On a high-cardinality
    /// text key whose groups share their count, that is every comparison, which would otherwise
    /// copy a million keys to keep a hundred.
    /// </remarks>
    /// <exception cref="VortexMemoryException">The outcome's account refuses a block: all the ranking took went back.</exception>
    internal static (Block<int> Groups, int Count) InOrder(
        AggregationQuery query, AggregationOutcome outcome, GroupOrder order, Block<int> groups, int count, long keep, CancellationToken cancellationToken)
    {
        ColumnShape[] keys = query.Keys;
        GroupKeys? index = outcome.Keys;
        int width = order.Keys.Length + keys.Length;
        ReadOnlySpan<int> all = groups.AsSpan(0, count);
        ColumnOrder?[] ready = new ColumnOrder?[width];
        MemoryAccount account = outcome.Account;
        Block<int> positions = Blocks.Rent<int>(account, count);
        StructStore? store = null;
        CanonicalArena? arena = null;
        try
        {
            // Each column of the chain: ordered already, read into the pool or from the index, or
            // built, at its place in the store.
            List<ResultColumn> built = [];
            int[] place = new int[width];
            for (int i = 0; i < order.Keys.Length; i++)
            {
                ResultColumn column = order.Keys[i].Field.Column(keys);
                ready[i] = column.OrderOf(outcome, all, order.Keys[i].Descending);
                if (ready[i] is null)
                {
                    place[i] = built.Count;
                    built.Add(column);
                }
            }

            bool indexed = index is not null;
            for (int k = 0; k < keys.Length; k++)
            {
                if (index is not null && index.Orders(k))
                {
                    ready[order.Keys.Length + k] = ColumnOrder.ForKeys(index, groups, k);
                    continue;
                }

                indexed = false;
                place[order.Keys.Length + k] = built.Count;
                built.Add(new KeyResultColumn($"$tie{k}", keys[k].Type, k));
            }

            CanonicalNode structure = default;
            if (built.Count > 0)
            {
                VortexField[] fields = new VortexField[built.Count];
                for (int i = 0; i < fields.Length; i++)
                {
                    fields[i] = new VortexField($"${i}", built[i].Type);
                }

                VortexSessionOptions options = query.Session.Options;
                store = (StructStore)ColumnStores.Create(VortexTypes.ToDType(VortexSchema.Create(fields), new DTypeArena()), account, options.Extensions);
                arena = new CanonicalArena(GroupBatches.ResultNodes(built.Count), account);
                for (int c = 0; c < built.Count; c++)
                {
                    built[c].Append(outcome, store.Children[c], all);
                }

                structure = arena.GetNode(store.Build(arena, count));
            }

            ColumnOrder[] orders = new ColumnOrder[width];
            for (int c = 0; c < width; c++)
            {
                orders[c] = ready[c]
                    ?? ColumnOrder.For(arena!, structure.GetFieldIndex(place[c]), built[place[c]].Type, c < order.Keys.Length && order.Keys[c].Descending);
            }

            for (int i = 0; i < count; i++)
            {
                positions[i] = i;
            }

            int kept;
            if (keep < count && order.Keys.Length > 0)
            {
                // The groups the order's columns put before the k-th, ranked by the whole chain;
                // then, of those tied with it, the first by the key alone.
                // An order of one column ranks in a loop typed on its values when it holds them.
                (int before, int tied) = order.Keys.Length == 1
                    ? orders[0].TopTied(positions, count, (int)keep, account, cancellationToken)
                    : GroupSort.TopTied(positions, count, new ChainOrder(orders[..order.Keys.Length]), (int)keep, account, cancellationToken);
                positions.AsSpan(0, before).Sort(new ChainOrder(orders));
                Span<int> ties = positions.AsSpan(before, tied);
                int need = (int)keep - before;
                kept = before + (indexed
                    ? GroupSort.TopK(ties, new IndexOrder(index!, groups, keys.Length), need, account, cancellationToken)
                    : GroupSort.TopK(ties, new ChainOrder(orders[order.Keys.Length..]), need, account, cancellationToken));
            }
            else if (keep >= count && GroupSort.TrySortByKeys(positions, count, orders, account, cancellationToken))
            {
                // Every group, each order of the chain keying its positions: sorted by their keys, with no comparison.
                kept = count;
            }
            else
            {
                kept = GroupSort.Sort(positions, count, new ChainOrder(orders), keep, account, cancellationToken);
            }

            if (kept == 0)
            {
                return (default, 0);
            }

            // The groups in their order, whoever asked for it gives back.
            Block<int> ordered = Blocks.Rent<int>(account, kept);
            for (int i = 0; i < kept; i++)
            {
                ordered[i] = groups[positions[i]];
            }

            return (ordered, kept);
        }
        finally
        {
            // What the chain read into the pool goes back; the orders over the store hold none of it.
            foreach (ColumnOrder? read in ready)
            {
                read?.Release();
            }

            Blocks.Return(account, positions);
            store?.Release();
            arena?.Reset();
        }
    }

    /// <summary>The groups the filter keeps, evaluated on the columns of the results it reads, a window of groups at a time.</summary>
    private static (Block<int> Groups, int Count) Filter(
        AggregationQuery query, AggregationOutcome outcome, int at, GroupFilter filter, Block<int> groups, int count, CancellationToken cancellationToken)
    {
        // A stream closes a table a batch: it keeps what it reads them into.
        GroupFilterRun run = outcome.Stream?.FilterRun(query, at, filter) ?? new GroupFilterRun(query, filter, outcome.Account);
        Block<int> kept = default;
        bool done = false;
        try
        {
            kept = Copied(outcome.Account, groups.AsSpan(0, count));
            int left = run.Keep(outcome, kept, count, cancellationToken);
            done = true;
            return (kept, left);
        }
        finally
        {
            if (!done)
            {
                Blocks.Return(outcome.Account, kept);
            }

            if (outcome.Stream is null)
            {
                run.Dispose();
            }
        }
    }

    /// <summary>
    /// A filter on groups and what it reads their results into: the columns, a store, an arena and
    /// the evaluator, made once for every batch of groups a stream closes.
    /// </summary>
    internal sealed class GroupFilterRun : IDisposable
    {
        private readonly ResultColumn[] _columns;
        private readonly StructStore _store;
        private readonly CanonicalArena _arena;
        private readonly FilterEvaluator _evaluator;
        private ScratchBlock<byte> _states;

        internal GroupFilterRun(AggregationQuery query, GroupFilter filter, MemoryAccount account)
        {
            _columns = new ResultColumn[filter.Fields.Length];
            VortexField[] fields = new VortexField[_columns.Length];
            for (int i = 0; i < _columns.Length; i++)
            {
                _columns[i] = filter.Fields[i].Column(query.Keys);
                fields[i] = new VortexField(_columns[i].Name, _columns[i].Type);
            }

            VortexSessionOptions options = query.Session.Options;
            _store = (StructStore)ColumnStores.Create(VortexTypes.ToDType(VortexSchema.Create(fields), new DTypeArena()), account, options.Extensions);
            _arena = new CanonicalArena(GroupBatches.ResultNodes(fields.Length), account);
            _evaluator = new FilterEvaluator(filter.Predicate);
        }

        /// <summary>Keeps in place, in their order, the first <paramref name="count"/> of <paramref name="groups"/> the filter keeps; their number.</summary>
        internal int Keep(AggregationOutcome outcome, Block<int> groups, int count, CancellationToken cancellationToken)
        {
            Scratch.Grow(ref _states, Math.Min(Window, Math.Max(count, 1)));
            int kept = 0;
            for (int first = 0; first < count; first += Window)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int n = Math.Min(Window, count - first);
                ReadOnlySpan<int> window = groups.AsSpan(first, n);
                _store.Truncate(0);
                for (int c = 0; c < _columns.Length; c++)
                {
                    _columns[c].Append(outcome, _store.Children[c], window);
                }

                _arena.ResetKeepingBlocks();
                int root = _store.Build(_arena, n);
                _evaluator.Evaluate(_arena, root, n, _states.AsSpan(0, n));

                // A group kept moves to the front, never past one not read yet.
                for (int i = 0; i < n; i++)
                {
                    if (_states[i] == Trilean.True)
                    {
                        groups[kept++] = groups[first + i];
                    }
                }
            }

            return kept;
        }

        public void Dispose()
        {
            _store.Release();
            _arena.Reset();
            Scratch.Return(ref _states);
        }
    }
}
