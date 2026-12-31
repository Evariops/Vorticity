using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>A column of a sort's chain: where it lies among the rows' columns, its type, and whether the largest comes first.</summary>
internal readonly record struct SortKey(FieldExpr Field, VortexType Type, bool Descending);

/// <summary>
/// Rows sorted by a chain of their columns: gathered in a store for as long as there is memory for them, and sorted there when
/// they all fit. Each time the engine asks for their room, those gathered so far are sorted and set aside in pages, a run, and
/// the runs are merged as the rows are read. Stable: rows of one key come in the order they came. Each column ranks as
/// <see cref="ColumnOrder"/> ranks it, a null last whichever the direction.
/// </summary>
/// <remarks>
/// The merge holds a chunk of each run, a page of it, and the batch it builds. What it holds of the runs goes back to them when
/// others need the room, so that a merge waiting for its reader, or for a page, holds up nobody. Runs too many for a chunk each
/// within the memory are merged by levels first, each level writing the rows once; and a merge that finds it cannot hold a
/// chunk of each of its own merges halves of them first.
/// </remarks>
internal sealed class ExternalSort : ISpillable, IAsyncDisposable
{
    private readonly VortexSession _session;
    private readonly DType _dtype;
    private readonly SortKey[] _keys;
    private readonly int[] _delivered;
    private readonly DType _deliveredType;
    private readonly Work _work;
    private readonly Workspace _space;
    private readonly int _batchRows;

    // The rows gathered, and room for their places in order, taken with them: laying them out takes no more memory. Whether
    // the places are in order, and how many of the first ones were given.
    private StructStore? _store;
    private Block<int> _positions;
    private bool _ranked;
    private int _given;

    // Nodes over the store's columns, and over parts of the rows added: they hold no bytes of their own.
    private readonly CanonicalArena _arena = new CanonicalArena(64, MemoryAccount.Kept);
    private readonly CanonicalArena _cut = new CanonicalArena(64, MemoryAccount.Kept);

    // The runs set aside, in the order their rows came; the one being written, its rows' node, and how many are in pages.
    private readonly List<Run> _runs = [];
    private readonly RowPager _pager = new RowPager();
    private Spool? _laying;
    private int _root;
    private int _laid;

    // The most bytes a row of the store held, which batches are cut by.
    private long _rowBytes;

    // What every text of the first key starts with in the runs written, null before the first that holds one.
    private byte[]? _shared;

    private Room? _room;
    private bool _disposed;

    /// <param name="session">The session whose types the rows are of.</param>
    /// <param name="schema">The rows' columns.</param>
    /// <param name="keys">The chain of columns the rows sort by, the first first.</param>
    /// <param name="delivered">The rows' columns the sorted batches hold, in order: the others serve the sort alone.</param>
    /// <param name="work">The query whose memory the rows are held in.</param>
    /// <param name="batchRows">The rows of a batch the sort delivers at most.</param>
    internal ExternalSort(VortexSession session, VortexSchema schema, SortKey[] keys, int[] delivered, Work work, int batchRows)
    {
        _session = session;
        _dtype = VortexTypes.ToDType(schema, new DTypeArena());
        _keys = keys;
        _delivered = delivered;
        VortexField[] fields = new VortexField[delivered.Length];
        for (int c = 0; c < fields.Length; c++)
        {
            fields[c] = schema[delivered[c]];
        }

        _deliveredType = VortexTypes.ToDType(VortexSchema.Create(fields), new DTypeArena());
        _work = work;
        _batchRows = batchRows;
        _space = work.Open(this);
    }

    /// <summary>
    /// The rows of a batch the sort delivers: what a batch may weigh (<see cref="Work.BatchBytes"/>) at the store's widest
    /// rows; a thousand at the fewest.
    /// </summary>
    private int GivenRows => _rowBytes == 0
        ? _batchRows
        : (int)Math.Clamp(_work.BatchBytes / _rowBytes, Math.Min(1_024, _batchRows), _batchRows);

    /// <summary>The rows of <paramref name="batch"/>, a struct of the sort's columns, gathered. One flow at a time adds.</summary>
    internal ValueTask AddAsync(RecordBatch batch, CancellationToken cancellationToken) => AddAsync(batch.Arena, batch.RootIndex, cancellationToken);

    /// <summary>As <see cref="AddAsync(RecordBatch, CancellationToken)"/>, of the rows of node <paramref name="root"/>.</summary>
    internal ValueTask AddAsync(CanonicalArena arena, int root, CancellationToken cancellationToken) =>
        AddAsync(arena, root, 0, arena.RecordRef(root).Length, cancellationToken);

    /// <summary>As <see cref="AddAsync(CanonicalArena, int, CancellationToken)"/>, of the rows from <paramref name="from"/> to before <paramref name="end"/>.</summary>
    internal async ValueTask AddAsync(CanonicalArena arena, int root, int from, int end, CancellationToken cancellationToken)
    {
        int rows = arena.RecordRef(root).Length;
        int count = end - from;
        while (from < end)
        {
            using Step step = await _space.StepAsync(cancellationToken);
            bool isEmpty = _store is not { Rows: > 0 };
            int taken = Math.Min(count, end - from);
            if (TryAppend(arena, root, from, taken, rows))
            {
                from += taken;
            }
            else if (isEmpty && taken > 1)
            {
                // Nothing of its own is left to make room with: fewer rows at once.
                count = taken / 2;
                _space.Wanted = 0;
            }
        }
    }

    /// <summary>The rows gathered that lie in memory now, for whoever adds them: those before them are in pages.</summary>
    internal int Gathered => _store?.Rows ?? 0;

    /// <summary>
    /// Keeps of the rows that lie in memory the first <paramref name="keep"/> in the chain's order, and tells
    /// <paramref name="last"/> of the last of them: its node, and its row there. False, and none told, when they are fewer
    /// than as many, or went to pages.
    /// </summary>
    /// <param name="keep">The rows to keep.</param>
    /// <param name="isMost">Whether most rows would enter a heap of those kept, which costs a dozen comparisons each: they are sorted whole then, by their keys, when there is room for those.</param>
    /// <param name="last">Told of the last row kept.</param>
    /// <param name="cancellationToken">Cancels the waits for memory.</param>
    internal async ValueTask<bool> TrimAsync(int keep, bool isMost, Action<CanonicalArena, int, int> last, CancellationToken cancellationToken)
    {
        while (true)
        {
            using Step step = await _space.StepAsync(cancellationToken);
            if (_store is not { } store || store.Rows < keep)
            {
                return false;
            }

            if (TryTrim(store, keep, isMost, last))
            {
                return true;
            }
        }
    }

    private bool TryTrim(StructStore store, int keep, bool isMost, Action<CanonicalArena, int, int> last)
    {
        CanonicalArena arena = new CanonicalArena(64, _space.Account);
        StructStore kept = NewStore(_dtype, _space.Account);
        ColumnOrder[] chain = [];
        try
        {
            int rows = store.Rows;
            int root = store.Build(arena, rows);
            chain = Chain(arena, root, rows);
            Number(rows);
            _ranked = false;
            int count = isMost && GroupSort.TrySortByKeys(_positions, rows, chain[..^1], _space.Account, CancellationToken.None)
                ? Math.Min(rows, keep)
                : GroupSort.Sort(_positions, rows, new ChainOrder(chain), keep, _space.Account, CancellationToken.None);
            int gathered = CanonicalFilter.Apply(arena, root, _positions.AsSpan(0, count));
            StoreRows.Append(kept, arena, gathered, validated: true);
            _ = kept.Build(arena, kept.Rows);
            kept.Commit();
            last(arena, gathered, count - 1);
            (_store, kept) = (kept, store);
            return true;
        }
        catch (VortexMemoryException) when (_space.IsRefused)
        {
            return false;
        }
        finally
        {
            Array.ForEach(chain, static order => order.Release());
            arena.Reset();
            kept.Release();
        }
    }

    /// <summary>
    /// Keeps of the rows that lie in memory the first <paramref name="keep"/> of each value of the first <paramref name="keys"/>
    /// columns of the chain, sorted. Nothing when they went to pages.
    /// </summary>
    internal async ValueTask TrimByAsync(int keep, int keys, CancellationToken cancellationToken)
    {
        for (bool isDone = false; !isDone;)
        {
            using Step step = await _space.StepAsync(cancellationToken);
            isDone = _store is not { Rows: > 0 } store || TryTrimBy(store, keep, keys);
        }
    }

    private bool TryTrimBy(StructStore store, int keep, int keys)
    {
        CanonicalArena arena = new CanonicalArena(64, _space.Account);
        StructStore kept = NewStore(_dtype, _space.Account);
        ColumnOrder[] chain = [];
        try
        {
            int rows = store.Rows;
            int root = store.Build(arena, rows);
            Rank(arena, root, rows).Dispose();
            chain = Chain(arena, root, rows);
            Span<int> positions = _positions.AsSpan(0, rows);
            int count = 0;
            int met = 0;
            int last = -1;
            _ranked = false;
            foreach (int row in positions)
            {
                met = last >= 0 && IsSame(last, row) ? met + 1 : 1;
                last = row;
                positions[count] = row;
                count += met <= keep ? 1 : 0;
            }

            StoreRows.Append(kept, arena, CanonicalFilter.Apply(arena, root, positions[..count]), validated: true);
            _ = kept.Build(arena, kept.Rows);
            kept.Commit();
            (_store, kept) = (kept, store);
            return true;
        }
        catch (VortexMemoryException) when (_space.IsRefused)
        {
            return false;
        }
        finally
        {
            Array.ForEach(chain, static order => order.Release());
            arena.Reset();
            kept.Release();
        }

        bool IsSame(int a, int b)
        {
            for (int k = 0; k < keys; k++)
            {
                if (chain[k].Compare(a, b) != 0)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>The rows in order, a batch of the delivered columns at a time, once the last is gathered. The sort is disposed of after it.</summary>
    internal IAsyncEnumerator<RecordBatch> SortedAsync(CancellationToken cancellationToken)
    {
        _room ??= _work.OpenRoom();
        _room.Yields = true;
        return new SortedRows(this, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _space.Dispose(this, static sort => sort.LetStoreGo());
        _laying?.Dispose();
        foreach (Run run in _runs)
        {
            run.Pages.Dispose();
        }

        _runs.Clear();
        _room?.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    bool ISpillable.ToPages(in Step step)
    {
        int rows = _store?.Rows ?? 0;
        if (_disposed)
        {
            return true;
        }

        if (_laying is null)
        {
            if (rows == _given)
            {
                // Its reader has every row, or none came.
                LetStoreGo();
                return true;
            }

            Weigh();
            _arena.ResetKeepingBlocks();
            _root = _store!.Build(_arena, rows);
            using (Ranking first = Rank(_arena, _root, rows))
            {
                if (SharedOf(first.Order, _positions.AsSpan(_given, rows - _given)) is { } starts)
                {
                    _shared = _shared is null ? starts : _shared[.._shared.AsSpan().CommonPrefixLength(starts)];
                }
            }

            _laying = _work.NewSpool();
            _laid = _given;
        }

        if (!_pager.TryWrite(in step, _laying, _store!, _arena, _root, _positions.AsSpan(0, rows), ref _laid))
        {
            return false;
        }

        _runs.Add(new Run(_laying, _pager.Longest));
        _laying = null;
        LetStoreGo();
        return true;
    }

    /// <summary>
    /// Rows [<paramref name="from"/>, <paramref name="from"/> + <paramref name="count"/>) of the <paramref name="rows"/> of
    /// <paramref name="root"/> appended to the store, within a step; false, and none, when there is no room for them.
    /// </summary>
    private bool TryAppend(CanonicalArena arena, int root, int from, int count, int rows)
    {
        StructStore store = _store ??= NewStore(_dtype, _space.Account);
        int before = store.Rows;
        try
        {
            if (count < rows)
            {
                _cut.ResetKeepingBlocks();
                root = CanonicalSlice.SliceAcross(arena, _cut, root, from, count);
                arena = _cut;
            }

            StoreRows.Append(store, arena, root, validated: true);
            if (_positions.Length < store.Rows)
            {
                Blocks.Grow(_space.Account, ref _positions, Scratch.Capacity(store.Rows, _positions.Length));
            }

            // Built once now, the store has the room for all its validity: it is built again when there is none.
            _arena.ResetKeepingBlocks();
            _ = store.Build(_arena, store.Rows);
            store.Commit();
            _ranked = false;
            return true;
        }
        catch (VortexMemoryException) when (_space.IsRefused)
        {
            store.Truncate(before);
            return false;
        }
        finally
        {
            _arena.ResetKeepingBlocks();
            _cut.ResetKeepingBlocks();
        }
    }

    private StructStore NewStore(DType type, MemoryAccount account) => (StructStore)ColumnStores.Create(type, account, _session.Options.Extensions);

    private void Weigh()
    {
        if (_store is { Rows: > 0 } store)
        {
            _rowBytes = Math.Max(_rowBytes, (store.CommittedBytes / store.Rows) + 1);
        }
    }

    private void LetStoreGo()
    {
        _arena.Reset();
        _cut.Reset();
        _store?.Release();
        _store = null;
        Blocks.Return(_space.Account, _positions);
        _positions = default;
        _ranked = false;
        _given = 0;
    }

    /// <summary>
    /// Puts the places of the store's rows in the chain's order, ties in the order they came, unless they are; the order of the
    /// first key over them.
    /// </summary>
    private Ranking Rank(CanonicalArena arena, int root, int rows)
    {
        ColumnOrder[] chain = Chain(arena, root, rows);
        if (!_ranked)
        {
            Number(rows);

            // Keys of 64 bits where every column of the order gives them, sorted by radix, stable, so that the positions, in
            // their first order, break ties as the last of the chain would; comparisons in place otherwise, or where there is
            // no room for the keys.
            if (!GroupSort.TrySortByKeys(_positions, rows, chain[..^1], _space.Account, CancellationToken.None))
            {
                _positions.AsSpan(0, rows).Sort(new ChainOrder(chain));
            }

            _ranked = true;
        }

        return new Ranking(chain);
    }

    /// <summary>The orders of the sort's keys over the rows of <paramref name="root"/>, then the order the rows came in.</summary>
    private ColumnOrder[] Chain(CanonicalArena arena, int root, int rows)
    {
        ColumnOrder[] chain = new ColumnOrder[_keys.Length + 1];
        for (int k = 0; k < _keys.Length; k++)
        {
            int node = FilterEvaluator.Resolve(arena, root, _keys[k].Field, rows);
            chain[k] = ColumnOrder.For(arena, node, _keys[k].Type, _keys[k].Descending);
        }

        chain[^1] = ColumnOrder.Positions;
        return chain;
    }

    /// <summary>The places of the store's rows as they came.</summary>
    private void Number(int rows)
    {
        Span<int> positions = _positions.AsSpan(0, rows);
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = i;
        }
    }

    /// <summary>
    /// What every text of a sorted run's first key starts with: what the first and the last start with, between which the
    /// others lie. Null when the run holds none: a key of another type, or nulls alone.
    /// </summary>
    private static byte[]? SharedOf(ColumnOrder order, ReadOnlySpan<int> positions)
    {
        // The nulls come last, whichever the direction.
        int least = 0;
        int most = positions.Length;
        while (least < most)
        {
            int middle = (least + most) >> 1;
            if (order.Present(positions[middle]))
            {
                least = middle + 1;
            }
            else
            {
                most = middle;
            }
        }

        if (least == 0)
        {
            return null;
        }

        ReadOnlySpan<byte> first = order.Text(positions[0]);
        return first[..first.CommonPrefixLength(order.Text(positions[least - 1]))].ToArray();
    }

    /// <summary>
    /// The runs merged by levels until one merge reads them all at once (<see cref="RunLevels"/>): in order, so that rows of
    /// one key keep the order they came in.
    /// </summary>
    private async ValueTask CascadeAsync(CancellationToken cancellationToken)
    {
        List<Run> merged = await RunLevels.ReduceAsync(_runs, FanIn, MergedAsync, cancellationToken).ConfigureAwait(false);
        if (!ReferenceEquals(merged, _runs))
        {
            _runs.Clear();
            _runs.AddRange(merged);
        }
    }

    /// <summary>
    /// The runs a merge reads at once: as many as an eighth of the memory has room for a page or the longest chunk of each,
    /// which it holds decoded beside its page; two at least. Where a merge starts from, which finds by itself that it reads
    /// too many (<see cref="Merge.IsTooWide"/>).
    /// </summary>
    private int FanIn(IReadOnlyList<Run> runs)
    {
        long chunk = _work.PageBytes;
        foreach (Run run in runs)
        {
            chunk = Math.Max(chunk, run.Longest);
        }

        return (int)Math.Clamp(_work.Limit / 8 / chunk, 2, int.MaxValue);
    }

    /// <summary>The rows of <paramref name="runs"/>, every column of them, in one run.</summary>
    private async ValueTask<Run> MergedAsync(List<Run> runs, CancellationToken cancellationToken)
    {
        RowPager pager = new RowPager();
        Spool pages = _work.NewSpool();
        StructStore shape = NewStore(_dtype, MemoryAccount.Kept);
        using Workspace writing = _work.Open(PassingState.Instance);
        while (true)
        {
            Merge merge = new Merge(this, runs, isWhole: true, cancellationToken);
            await using (merge.ConfigureAwait(false))
            {
                while (await merge.MoveNextAsync().ConfigureAwait(false))
                {
                    RecordBatch batch = merge.Current;
                    for (int written = 0; written < batch.RowCount;)
                    {
                        using Step step = await writing.StepAsync(cancellationToken);
                        _ = pager.TryWrite(in step, pages, shape, batch.Arena, batch.RootIndex, Numbers.Upto(batch.RowCount), ref written);
                    }
                }
            }

            if (!merge.IsTooWide)
            {
                break;
            }

            // The rows left follow those written.
            runs = await HalvedAsync(runs, cancellationToken).ConfigureAwait(false);
        }

        foreach (Run run in runs)
        {
            run.Pages.Dispose();
        }

        return new Run(pages, pager.Longest);
    }

    /// <summary>The rows left of <paramref name="runs"/>, more than a merge reads at once, in two runs: each half's merged, in their order.</summary>
    private async ValueTask<List<Run>> HalvedAsync(List<Run> runs, CancellationToken cancellationToken)
    {
        int half = (runs.Count + 1) / 2;
        Run first = await MergedAsync(runs.GetRange(0, half), cancellationToken).ConfigureAwait(false);
        Run second = runs.Count - half == 1 ? runs[^1] : await MergedAsync(runs.GetRange(half, runs.Count - half), cancellationToken).ConfigureAwait(false);
        return [first, second];
    }

    /// <summary>
    /// The delivered columns of <paramref name="root"/>'s rows [<paramref name="start"/>, <paramref name="start"/> +
    /// <paramref name="count"/>) appended to <paramref name="into"/>, cut through <paramref name="cut"/>; every column with
    /// <paramref name="isWhole"/>, into a store of the sort's own.
    /// </summary>
    private void Append(StructStore into, CanonicalArena arena, int root, int start, int count, CanonicalArena cut, bool isWhole = false)
    {
        cut.ResetKeepingBlocks();
        int window = CanonicalSlice.SliceAcross(arena, cut, root, start, count);
        if (isWhole)
        {
            StoreRows.Append(into, cut, window, validated: true);
            return;
        }

        CanonicalNode node = cut.GetNode(window);
        for (int c = 0; c < _delivered.Length; c++)
        {
            StoreRows.Append(into.Children[c], cut, node.GetFieldIndex(_delivered[c]), validated: true);
        }
    }

    /// <summary>The orders of a chain over the rows of one node, let go together; the first of them.</summary>
    private readonly struct Ranking(ColumnOrder[] chain) : IDisposable
    {
        internal ColumnOrder Order => chain[0];

        public void Dispose() => Array.ForEach(chain, static order => order.Release());
    }

    /// <summary>Rows in order, in pages, and the bytes of their longest chunk.</summary>
    private readonly record struct Run(Spool Pages, int Longest);

    /// <summary>
    /// The rows in order: those of the store where they lie for as long as they stay there, then those of the runs, once there
    /// is one.
    /// </summary>
    private sealed class SortedRows(ExternalSort sort, CancellationToken cancellationToken) : IAsyncEnumerator<RecordBatch>
    {
        private readonly CanonicalArena _gathered = new CanonicalArena(64, sort._room!.Account);
        private StructStore? _out;
        private CanonicalArena? _outArena;
        private CanonicalArena? _cut;
        private RecordBatch? _current;
        private long _rows;
        private int _most = int.MaxValue;
        private Merge? _merge;

        // The sort's.
        private Room Room => sort._room!;

        public RecordBatch Current => _merge?.Current ?? _current ?? throw new InvalidOperationException("The stream has no current batch.");

        [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
        public async ValueTask<bool> MoveNextAsync()
        {
            // The batch before is its reader's no more.
            _current?.Dispose();
            while (_merge is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await Room.FitAsync(cancellationToken).ConfigureAwait(false))
                {
                    _most = Room.Halve(Math.Min(_most, sort._batchRows));
                    continue;
                }

                using (Step step = await sort._space.StepAsync(cancellationToken))
                {
                    if (sort._runs.Count == 0)
                    {
                        if (sort._store is not { } store || store.Rows == sort._given)
                        {
                            return false;
                        }

                        if (TryNext(store))
                        {
                            Room.Settle();
                            return true;
                        }

                        continue;
                    }
                }

                // Its rows went to pages, or those before them had: the last ones follow.
                LetBatchGo();
                await sort._space.EmptyAsync(cancellationToken).ConfigureAwait(false);
                await sort.CascadeAsync(cancellationToken).ConfigureAwait(false);
                _merge = new Merge(sort, sort._runs, isWhole: false, cancellationToken) { Delivered = _rows };
            }

            while (!await _merge.MoveNextAsync().ConfigureAwait(false))
            {
                if (!_merge.IsTooWide)
                {
                    return false;
                }

                // The rows left of the runs, half as many of them to read at once.
                long delivered = _merge.Delivered;
                await _merge.DisposeAsync().ConfigureAwait(false);
                List<Run> left = await sort.HalvedAsync(sort._runs, cancellationToken).ConfigureAwait(false);
                sort._runs.Clear();
                sort._runs.AddRange(left);
                _merge = new Merge(sort, sort._runs, isWhole: false, cancellationToken) { Delivered = delivered };
            }

            Room.Settle();
            return true;
        }

        /// <summary>The next rows of <paramref name="store"/> copied into a batch; false when the room has no place for them now.</summary>
        private bool TryNext(StructStore store)
        {
            try
            {
                sort.Weigh();
                int rows = store.Rows;
                int root = store.Build(_gathered, rows);
                sort.Rank(_gathered, root, rows).Dispose();
                int count = Math.Min(Math.Min(_most, sort.GivenRows), rows - sort._given);
                int gathered = CanonicalFilter.Apply(_gathered, root, sort._positions.AsSpan(sort._given, count));
                _out ??= sort.NewStore(sort._deliveredType, Room.Account);
                _outArena ??= new CanonicalArena(64, Room.Account);
                _cut ??= new CanonicalArena(64, Room.Account);
                _out.Truncate(0);
                sort.Append(_out, _gathered, gathered, 0, count, _cut);
                _outArena.ResetKeepingBlocks();
                _current = RecordBatch.Over(_outArena, _out.Build(_outArena, count), _rows, _current);
                sort._given += count;
                _rows += count;
                return true;
            }
            catch (VortexMemoryException) when (Room.IsRefused)
            {
                LetBatchGo();
                return false;
            }
            finally
            {
                // Nothing of the store is read past the step.
                _cut?.ResetKeepingBlocks();
                _gathered.ResetKeepingBlocks();
            }
        }

        private void LetBatchGo()
        {
            _out?.Release();
            _out = null;
            _outArena?.Reset();
            _cut?.Reset();
            _gathered.Reset();
        }

        public ValueTask DisposeAsync()
        {
            _current?.Dispose();
            LetBatchGo();
            return _merge?.DisposeAsync() ?? ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// The runs merged: a cursor a run, a chunk of it at a time, in a tree of losers by the row each stands on, ties to the
    /// earlier run. The delivered columns, or with <see cref="_isWhole"/> every column, for a run of a level of the merge.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A batch is built within one step, from the rows of the chunks in memory: it ends where the first of them does, or where
    /// it is full. The next chunk is taken at the next step. Between two, all the cursors hold may go back to their runs.
    /// </para>
    /// <para>
    /// A batch's rows are chosen first, the cursor each comes from noted; each chunk's rows then go to the batch's store in
    /// one stretch, and every column is put in the rows' order at once. Copied as they were chosen, a stretch of one run at a
    /// time, they were a cut and a copy of each column for nearly every row of a key in no order.
    /// </para>
    /// </remarks>
    private sealed class Merge : ISpillable, IAsyncEnumerator<RecordBatch>
    {
        /// <summary>The rows in a row a run gives before its stretch is looked for rather than walked.</summary>
        private const int Stretch = 4;

        /// <summary>
        /// The times what it holds may go back to the runs between two batches, for others' needs or its own, before it is
        /// taken for too wide.
        /// </summary>
        private const int MostEmptied = 3;

        /// <summary>The rows of a batch below which it is the runs read at once that are too many, and not the batch that is too long.</summary>
        private const int FewRows = 64;

        private readonly ExternalSort _sort;
        private readonly bool _isWhole;
        private readonly CancellationToken _cancellationToken;
        private readonly Workspace _space;
        private readonly Room _room;

        // The cursors, a run's each; the word of the row each stands on (ColumnOrder.Leads), the greatest past its run's end; and
        // the tree over them: at 0 the cursor whose row comes first, at each other node the one that lost there to a row before
        // its own, the node above cursor i being (i + count) / 2.
        private readonly Cursor[] _cursors;
        private readonly ulong[] _leads;
        private readonly int[] _tree;
        private int _live;

        // Whether every cursor stands on a row, or past its last, and the tree is made; but for the one whose chunk the last
        // batch ended, -1 for none.
        private bool _seated;
        private int _ended = -1;

        // Where each cursor stood as the batch began.
        private readonly int[] _from;

        // The times all it holds went back to the runs since the last batch: its own doing, once nobody else lacks anything.
        private int _emptied;

        private StructStore? _out;
        private readonly CanonicalArena _outArena;
        private readonly CanonicalArena _cut;
        private RecordBatch? _current;
        private int _most = int.MaxValue;

        // The batch being built: for each of its rows the number of the chunk it comes from, then its place in the store; where
        // the rows of each numbered chunk start in the store; and the rows in the store.
        private Block<int> _places;
        private readonly List<int> _starts = [];
        private int _staged;

        internal Merge(ExternalSort sort, List<Run> runs, bool isWhole, CancellationToken cancellationToken)
        {
            _sort = sort;
            _isWhole = isWhole;
            _cancellationToken = cancellationToken;
            _space = sort._work.OpenReader(this);
            _room = sort._room!;
            _cursors = new Cursor[runs.Count];
            for (int c = 0; c < _cursors.Length; c++)
            {
                _cursors[c] = new Cursor(sort, runs[c].Pages, c);
            }

            _leads = new ulong[runs.Count];
            _tree = new int[runs.Count];
            _from = new int[runs.Count];
            _outArena = new CanonicalArena(64, _room.Account);
            _cut = new CanonicalArena(64, _room.Account);
        }

        /// <summary>The rows given so far, those given before the merge among them.</summary>
        internal long Delivered { get; set; }

        /// <summary>
        /// Whether the merge stopped because the memory does not hold a chunk of each of its runs at once: it gave back what it
        /// held of them, and fewer are to be merged first.
        /// </summary>
        internal bool IsTooWide { get; private set; }

        public RecordBatch Current => _current ?? throw new InvalidOperationException("The stream has no current batch.");

        [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
        public async ValueTask<bool> MoveNextAsync()
        {
            _current?.Dispose();
            while (true)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (_emptied > MostEmptied && _cursors.Length > 2)
                {
                    await _space.EmptyAsync(_cancellationToken).ConfigureAwait(false);
                    IsTooWide = true;
                    return false;
                }

                if (!await _room.FitAsync(_cancellationToken).ConfigureAwait(false))
                {
                    int rows = Math.Min(_most, _sort._batchRows);
                    if (rows <= FewRows && _cursors.Length > 2)
                    {
                        // What it holds of the runs leaves no place for a batch worth its while: fewer are to be read at once.
                        _room.Smaller();
                        _emptied = MostEmptied + 1;
                        continue;
                    }

                    _most = _room.Halve(rows);
                    continue;
                }

                Task? landing;
                try
                {
                    using (Step step = await _space.StepAsync(_cancellationToken))
                    {
                        if (TrySeat(in step, out landing))
                        {
                            if (_live == 0)
                            {
                                return false;
                            }

                            if (TryBuild())
                            {
                                _space.GoesFurther();
                                _emptied = 0;
                                return true;
                            }
                        }
                    }
                }
                catch (VortexMemoryException) when (_cursors.Length > 2 && _emptied <= MostEmptied)
                {
                    // Nobody has the room of its next chunk to give: fewer are to be held at once.
                    _emptied = MostEmptied + 1;
                    continue;
                }

                await Spool.LandedAsync(landing, _cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        bool ISpillable.ToPages(in Step step)
        {
            _seated = false;
            _ended = -1;
            foreach (Cursor cursor in _cursors)
            {
                if (!cursor.TryPutBack(in step))
                {
                    return false;
                }
            }

            _emptied++;
            return true;
        }

        public ValueTask DisposeAsync()
        {
            _current?.Dispose();
            LetBatchGo();
            _space.Dispose(this, static merge => Array.ForEach(merge._cursors, cursor => cursor.LetGo(merge._space)));
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Puts every cursor on a row, its next chunk read, or past its last; false when a chunk is not in memory, or has no
        /// room there: at the next step it is, once <paramref name="landing"/> is over when there is one.
        /// </summary>
        private bool TrySeat(in Step step, out Task? landing)
        {
            landing = null;
            if (_seated)
            {
                if (_ended < 0)
                {
                    return true;
                }

                if (!_cursors[_ended].TryStand(in step, out landing))
                {
                    return false;
                }

                _live -= _cursors[_ended].IsDone ? 1 : 0;
                _leads[_ended] = _cursors[_ended].Lead;
                Climb(_ended);
                _ended = -1;
                return true;
            }

            _live = 0;
            for (int c = 0; c < _cursors.Length; c++)
            {
                if (!_cursors[c].TryStand(in step, out landing))
                {
                    return false;
                }

                _live += _cursors[c].IsDone ? 0 : 1;
                _leads[c] = _cursors[c].Lead;
            }

            // Each cursor climbs until a node no other reached, which keeps it: the last up is the first of all.
            _tree.AsSpan().Fill(-1);
            for (int c = 0; c < _tree.Length; c++)
            {
                Climb(c);
            }

            _seated = true;
            return true;
        }

        /// <summary>The next batch; false when the room has no place for it now, the cursors back where they stood.</summary>
        private bool TryBuild()
        {
            for (int c = 0; c < _cursors.Length; c++)
            {
                _from[c] = _cursors[c].Row;
            }

            try
            {
                int most = Math.Min(_most, _sort.GivenRows);
                _out ??= _sort.NewStore(_isWhole ? _sort._dtype : _sort._deliveredType, _room.Account);
                _out.Truncate(0);
                Blocks.Ensure(_room.Account, ref _places, most);
                _starts.Clear();
                _staged = 0;
                int rows = Choose(most);
                foreach (Cursor cursor in _cursors)
                {
                    Stage(cursor);
                }

                _outArena.ResetKeepingBlocks();
                int root = _out.Build(_outArena, rows);
                if (Place(rows))
                {
                    root = CanonicalFilter.Apply(_outArena, root, _places.AsSpan(0, rows));
                }

                _current = RecordBatch.Over(_outArena, root, Delivered, _current);
                Delivered += rows;
                return true;
            }
            catch (VortexMemoryException) when (_room.IsRefused)
            {
                for (int c = 0; c < _cursors.Length; c++)
                {
                    (_cursors[c].Row, _cursors[c].Taken, _cursors[c].Number) = (_from[c], _from[c], -1);
                }

                _seated = false;
                _ended = -1;
                LetBatchGo();
                return false;
            }
            finally
            {
                // Nothing of the chunks is read past the step.
                _cut.ResetKeepingBlocks();
            }
        }

        private void LetBatchGo()
        {
            _out?.Release();
            _out = null;
            _outArena.Reset();
            _cut.Reset();
            Blocks.Return(_room.Account, _places);
            _places = default;
        }

        /// <summary>The next rows of the batch, <paramref name="most"/> at most, until the first cursor's chunk ends; how many.</summary>
        private int Choose(int most)
        {
            Span<int> places = _places.AsSpan(0, most);
            int rows = 0;
            int last = -1;
            int stretch = 0;
            while (rows < places.Length)
            {
                int leaf = _tree[0];
                Cursor top = _cursors[leaf];
                if (top.Number < 0)
                {
                    top.Number = _starts.Count;
                    _starts.Add(0);
                }

                int row = top.Row;
                int end = row + 1;
                stretch = leaf == last ? stretch + 1 : 0;
                last = leaf;
                if (stretch >= Stretch || _live == 1)
                {
                    end = Math.Min(top.Rows, row + (places.Length - rows));
                    end = _live == 1 ? end : Before(top, end, _cursors[Second(leaf)]);
                    places.Slice(rows, end - row).Fill(top.Number);
                    rows += end - row;
                }
                else
                {
                    places[rows++] = top.Number;
                }

                top.Row = end;
                if (end == top.Rows)
                {
                    _ended = leaf;
                    break;
                }

                _leads[leaf] = top.Leads[end];
                Climb(leaf);
            }

            return rows;
        }

        /// <summary>The cursor whose row comes next after the first's: the first of those that lost to it on its way up.</summary>
        private int Second(int leaf)
        {
            int second = -1;
            for (int node = (leaf + _tree.Length) >> 1; node > 0; node >>= 1)
            {
                int other = _tree[node];
                second = second < 0 || Precedes(other, second) ? other : second;
            }

            return second;
        }

        /// <summary>
        /// Cursor <paramref name="cursor"/>, on another row, up the tree from its leaf: at each node the later of it and the one
        /// there stays, and the other goes on; or, as the tree is made, to the first node that holds none.
        /// </summary>
        /// <remarks>No branch on which of two rows comes first, which for a key in no order is a guess lost every other time.</remarks>
        private void Climb(int cursor)
        {
            Span<int> tree = _tree;
            Span<ulong> leads = _leads;
            ulong lead = leads[cursor];
            for (int node = (cursor + tree.Length) >> 1; node > 0; node >>= 1)
            {
                int other = tree[node];
                if (other < 0)
                {
                    tree[node] = cursor;
                    return;
                }

                ulong against = leads[other];
                int before = against == lead ? (Precedes(other, cursor) ? -1 : 0) : -(against < lead ? 1 : 0);
                int turned = (other ^ cursor) & before;
                tree[node] = other ^ turned;
                cursor ^= turned;
                lead ^= (against ^ lead) & (ulong)(long)before;
            }

            tree[0] = cursor;
        }

        /// <summary>Whether the row cursor <paramref name="a"/> stands on comes before cursor <paramref name="b"/>'s; one past its run's end comes after all.</summary>
        private bool Precedes(int a, int b)
        {
            Cursor x = _cursors[a];
            Cursor y = _cursors[b];
            return !x.IsDone && (y.IsDone || Compare(x, x.Row, y, y.Row) < 0);
        }

        /// <summary>
        /// The end, <paramref name="end"/> at most, of the top's rows from its own that come before the next cursor's row: looked
        /// for in steps that double, then between the last two, so that a long stretch of them costs a few comparisons.
        /// </summary>
        private static int Before(Cursor top, int end, Cursor next)
        {
            // The top's own row comes first; the rows after it are in order.
            int before = top.Row;
            int step = 1;
            while (before + step < end && Compare(top, before + step, next, next.Row) < 0)
            {
                before += step;
                step <<= 1;
            }

            int past = Math.Min(end, before + step);
            while (past - before > 1)
            {
                int middle = (int)(((uint)before + (uint)past) >> 1);
                if (Compare(top, middle, next, next.Row) < 0)
                {
                    before = middle;
                }
                else
                {
                    past = middle;
                }
            }

            return past;
        }

        /// <summary>The rows of <paramref name="cursor"/>'s chunk chosen for the batch appended to its store, in one stretch.</summary>
        private void Stage(Cursor cursor)
        {
            if (cursor.Number < 0)
            {
                return;
            }

            int rows = cursor.Row - cursor.Taken;
            _starts[cursor.Number] = _staged;
            _sort.Append(_out!, cursor.Arena, cursor.Root, cursor.Taken, rows, _cut, _isWhole);
            _staged += rows;
            cursor.Taken = cursor.Row;
            cursor.Number = -1;
        }

        /// <summary>The number of each row's chunk made its place in the store, a chunk's rows chosen in their order; whether any row lies elsewhere than where it goes.</summary>
        private bool Place(int rows)
        {
            Span<int> starts = CollectionsMarshal.AsSpan(_starts);
            Span<int> places = _places.AsSpan(0, rows);
            int moved = 0;
            for (int i = 0; i < places.Length; i++)
            {
                int place = starts[places[i]]++;
                places[i] = place;
                moved |= place ^ i;
            }

            return moved != 0;
        }

        /// <summary>
        /// Row <paramref name="a"/> of <paramref name="x"/>'s chunk against row <paramref name="b"/> of <paramref name="y"/>'s,
        /// by the words of the chain's first column, then by the chain, then the earlier run.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Compare(Cursor x, int a, Cursor y, int b)
        {
            ulong left = x.Leads[a];
            ulong right = y.Leads[b];
            return left != right ? (left < right ? -1 : 1) : CompareChains(x, a, y, b);
        }

        private static int CompareChains(Cursor x, int a, Cursor y, int b)
        {
            for (int k = 0; k < x.Orders.Length; k++)
            {
                int order = x.Orders[k].CompareAcross(a, y.Orders[k], b);
                if (order != 0)
                {
                    return order;
                }
            }

            return x.Ordinal.CompareTo(y.Ordinal);
        }
    }

    /// <summary>
    /// A run read a chunk at a time, within the steps of the merge's space: the chunk it stands in, its row there, and the
    /// orders of the chain's columns over it.
    /// </summary>
    private sealed class Cursor(ExternalSort sort, Spool run, int ordinal)
    {
        private readonly RowPageReader _reader = new RowPageReader(run);
        private StructStore? _store;
        private Block<ulong> _leads;

        internal int Ordinal => ordinal;

        /// <summary>Whether its run is over.</summary>
        internal bool IsDone { get; private set; }

        /// <summary>The nodes of the chunk's rows; they hold no bytes of their own.</summary>
        internal CanonicalArena Arena { get; } = new CanonicalArena(64, MemoryAccount.Kept);

        internal int Root { get; private set; }

        internal int Row { get; set; }

        internal int Rows { get; private set; }

        /// <summary>The first of the chunk's rows no batch of the merge took.</summary>
        internal int Taken { get; set; }

        /// <summary>The chunk's number among those the merge's batch takes rows of, -1 for none.</summary>
        internal int Number { get; set; } = -1;

        internal ColumnOrder[] Orders { get; } = new ColumnOrder[sort._keys.Length];

        /// <summary>The first column's words over the chunk's rows (<see cref="ColumnOrder.Leads"/>).</summary>
        internal Block<ulong> Leads => _leads;

        /// <summary>The word of the row it stands on, the greatest past the run's last.</summary>
        internal ulong Lead => IsDone ? ulong.MaxValue : _leads[Row];

        /// <summary>Puts it on a row, the first of its next chunk when it has read the last, or past its run's end; false when that chunk is not there yet.</summary>
        internal bool TryStand(in Step step, out Task? landing)
        {
            landing = null;
            if (IsDone || Row < Rows)
            {
                return true;
            }

            LetOrdersGo();
            _store ??= sort.NewStore(sort._dtype, step.Space.Account);
            int rows = _reader.Read(in step, _store, out landing);
            if (rows == RowPageReader.NotNow)
            {
                return false;
            }

            if (rows == 0)
            {
                IsDone = true;
                LetGo(step.Space);
                return true;
            }

            try
            {
                Blocks.Ensure(step.Space.Account, ref _leads, rows);
                Root = _store.Build(Arena, rows);
            }
            catch (VortexMemoryException) when (step.Space.IsRefused)
            {
                // Read again from its page.
                Arena.ResetKeepingBlocks();
                return false;
            }

            _reader.Done(in step);
            (Row, Taken, Rows) = (0, 0, rows);
            for (int k = 0; k < Orders.Length; k++)
            {
                int node = FilterEvaluator.Resolve(Arena, Root, sort._keys[k].Field, rows);
                Orders[k] = ColumnOrder.For(Arena, node, sort._keys[k].Type, sort._keys[k].Descending);
            }

            Orders[0].Leads(_leads.AsSpan(0, rows), sort._shared?.Length ?? 0);
            return true;
        }

        /// <summary>What it took of its run and did not give goes back there; false when a page is refused.</summary>
        internal bool TryPutBack(in Step step)
        {
            if (Row < Rows
                ? !_reader.TryPutBack(in step, _store!, Arena, Root, Numbers.Upto(Rows)[Row..Rows])
                : !_reader.TryPutBack(in step))
            {
                return false;
            }

            LetGo(step.Space);
            return true;
        }

        /// <summary>Lets go of the chunk it stands in.</summary>
        internal void LetGo(Workspace space)
        {
            LetOrdersGo();
            Arena.Reset();
            _store?.Release();
            _store = null;
            Blocks.Return(space.Account, _leads);
            _leads = default;
            (Row, Taken, Rows) = (0, 0, 0);
        }

        private void LetOrdersGo()
        {
            foreach (ColumnOrder? order in Orders)
            {
                order?.Release();
            }

            Orders.AsSpan().Clear();
            Arena.ResetKeepingBlocks();
        }
    }
}
