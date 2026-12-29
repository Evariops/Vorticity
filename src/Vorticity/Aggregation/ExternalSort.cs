using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.IO;
using Vorticity.Layouts;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>A column of a sort's chain: where it lies among the rows' columns, its type, and whether the largest comes first.</summary>
internal readonly record struct SortKey(FieldExpr Field, VortexType Type, bool Descending);

/// <summary>
/// Rows sorted by a chain of their columns under a query's memory:
/// gathered into a store while the memory holds them, and sorted there when they all fit. Past that,
/// each store's worth is sorted and written to the scratch as a run, a Vortex file of its own in the
/// session's scratch directory, and the runs are merged back a batch at a time. Stable: rows of one key come in the order they came. Each column ranks as
/// <see cref="ColumnOrder"/> ranks it, a null last whichever the direction.
/// </summary>
/// <remarks>
/// It reserves its store's rows twice, a store growing by doubling, and a position and a bit a key
/// column for each row; the store goes to a run once that passes a quarter of the budget's ceiling,
/// the rest left to what feeds it, or once the budget refuses it. The merge holds a block a run and
/// the batch it builds, under the query's account: each run is written in blocks of a
/// <see cref="RunBlocks"/>th of its rows, a chunk a block, and read back a block at a time, so that
/// the runs' cursors hold a <see cref="RunBlocks"/>th of a run each, and the batch it builds a quarter
/// of the ceiling at most. Read whole, as they were written, forty runs of a sort ten times its budget
/// held ten times its budget. A run merged of others is written in several files, of
/// <see cref="RunBlocks"/> blocks each, one of them open at a time: a file open holds its footer and its
/// layout, which grow with its blocks, 150 KiB for one of 2.8 MB. The runs' files are written as the writer writes them fastest, without
/// statistics, and deleted once the sort is.
/// </remarks>
internal sealed class ExternalSort : IAsyncDisposable
{
    private static readonly VortexWriteOptions RunOptions = new VortexWriteOptions { Compression = CompressionProfile.Fastest, WriteStatistics = false };

    private static readonly VortexOpenOptions RunOpening = new VortexOpenOptions { LeastTail = true };

    /// <summary>The blocks a file of a run is written in, each read back alone by the merge.</summary>
    private const int RunBlocks = 32;

    /// <summary>The fewest rows of a run's block.</summary>
    private const int LeastRunBlockRows = 256;

    /// <summary>
    /// What a cursor keeps beside its file and the blocks of a page and more its account counts, whatever the run: its scan,
    /// its arena's records and its context's, 24 KiB measured over three columns.
    /// </summary>
    private const int CursorBytes = 24 * 1_024;

    /// <summary>
    /// The fewest rows of a run that is one of several a store's rows are cut in, a lane each: under them, its blocks are so
    /// short that writing one costs more than its rows, and the writer already spreads a wide row's columns over the lanes.
    /// </summary>
    private const int LeastPartRows = 32 * 1_024;

    // The most bytes a row of the store held, which the merge builds its batches by.
    private long _rowBytes;

    // What a cursor over a run holds that its account does not count, weighed over the largest of the runs' files; and that
    // of the cursors of the merges under way, held before the first is opened (HoldCursorsAsync).
    private long _cursorBytes;
    private long _cursorsHeld;

    // What every text of the first key starts with in the runs written, null before the first that holds one.
    private byte[]? _shared;

    private readonly VortexSession _session;
    private readonly VortexSchema _schema;
    private readonly DType _dtype;
    private readonly SortKey[] _keys;
    private readonly int[] _delivered;
    private readonly DType _deliveredType;
    private readonly QueryMemory? _memory;
    private readonly long _runBytes;
    private readonly int _batchRows;
    private readonly List<Run> _runs = [];
    private string? _directory;
    private StructStore? _store;
    private CanonicalArena? _arena;
    private long _held;
    private bool _disposed;

    // The store wrote a run and kept the blocks of its rows: it may hold many times what its rows need.
    private bool _worn;

    // Its rows are being delivered: none is written aside any more (GiveWayAsync).
    private bool _sorting;

    // The bytes of the runs the sort holds of its session's scratch budget, when it has one.
    private long _scratch;

    // Of those, the bytes of the runs the sort merged and the system would not delete: they stay reserved, on the disk.
    private long _kept;

    /// <summary>What a run's file is named with, before the process and a guid: what a sort's sweep looks for.</summary>
    private const string RunPrefix = "vorticity-sort-";

    /// <summary>The age past which a run left in the scratch directory is a sort's that ended without deleting it.</summary>
    private static readonly TimeSpan LeftFor = TimeSpan.FromDays(1);

    /// <param name="session">The session whose pool, scratch directory and writer the sort uses.</param>
    /// <param name="schema">The rows' columns.</param>
    /// <param name="keys">The chain of columns the rows sort by, the first first.</param>
    /// <param name="delivered">The rows' columns the sorted batches hold, in order: the others serve the sort alone.</param>
    /// <param name="memory">What the sort reserves its rows under; null for none.</param>
    /// <param name="batchRows">The rows of a batch the sort delivers and writes its runs in.</param>
    internal ExternalSort(VortexSession session, VortexSchema schema, SortKey[] keys, int[] delivered, QueryMemory? memory, int batchRows)
    {
        _session = session;
        _schema = schema;
        _dtype = VortexTypes.ToDType(schema, new DTypeArena());
        _keys = keys;
        _delivered = delivered;
        VortexField[] fields = new VortexField[delivered.Length];
        for (int c = 0; c < fields.Length; c++)
        {
            fields[c] = schema[delivered[c]];
        }

        _deliveredType = VortexTypes.ToDType(VortexSchema.Create(fields), new DTypeArena());
        _memory = memory;
        _attempts = memory?.Attempts();
        _runBytes = memory is null ? long.MaxValue : Math.Max(64 * 1024, memory.Ceiling / 4);
        _batchRows = batchRows;
    }

    /// <summary>Whom the sort's rows and the batches it delivers are counted for: its query, until the query's memory is given back.</summary>
    private MemoryAccount Account => (MemoryAccount?)_attempts ?? MemoryAccount.Caller;

    // Its account under a query's memory: what it gathers, merges and delivers is refused while it can be started again.
    private readonly QueryMemory.AttemptAccount? _attempts;

    /// <summary>What the sort does until disposed can be started again, unless <paramref name="alone"/>: nothing else goes on then that would make room.</summary>
    private QueryMemory.AttemptAccount.Attempt? Tries(bool alone) => _attempts?.Tries(refuses: !alone);

    /// <summary>The account of a run written, which starts again when refused, unless <paramref name="alone"/>.</summary>
    private RunAccount AccountOfRun(QueryMemory memory, bool alone) => new RunAccount(QueryMemoryBudget.JobsOf(_session), memory.Attempts(tries: !alone));

    /// <summary>
    /// The rows of a batch the merge builds: what a quarter of the ceiling holds at the store's widest rows, each held twice,
    /// as the runs give it and in its place; a thousand at the fewest.
    /// </summary>
    private int MergeRows => _memory is null || _rowBytes == 0
        ? _batchRows
        : (int)Math.Clamp(_memory.Ceiling / 4 / (2 * _rowBytes), 1_024, _batchRows);

    /// <summary>
    /// The rows of <paramref name="batch"/>, a struct of the sort's columns, gathered; the rows gathered
    /// before written as a run first when the memory holds them no more.
    /// </summary>
    internal ValueTask AddAsync(RecordBatch batch, CancellationToken cancellationToken) => AddAsync(batch.Arena, batch.RootIndex, cancellationToken);

    /// <summary>As <see cref="AddAsync(RecordBatch, CancellationToken)"/>, of the rows of node <paramref name="root"/>.</summary>
    internal async ValueTask AddAsync(CanonicalArena arena, int root, CancellationToken cancellationToken)
    {
        await _gathering.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await GatherAsync(arena, root, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gathering.Release();
        }
    }

    // Held by what adds rows, and by a step of the same query that has the rows gathered written before it waits for memory.
    private readonly SemaphoreSlim _gathering = new SemaphoreSlim(1, 1);

    /// <summary>
    /// The rows gathered so far written as a run, and the store they lay in let go, for a step of the same query about to
    /// wait for memory (<see cref="QueryMemory.GivesWay"/>); nothing for too few of them to make a run, in a store no larger.
    /// </summary>
    internal async ValueTask GiveWayAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _held) is > 0 and long held && held < Math.Min(QueryMemory.Chunk, _runBytes / 2) && !Volatile.Read(ref _worn))
        {
            return;
        }

        await _gathering.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _sorting || _store is null)
            {
                return;
            }

            // Its rows written, a store keeps its blocks for the next: 10 MiB a query that waited and held no row, or a few,
            // 32 of them waiting on each other's.
            await WriteRunAsync(cancellationToken).ConfigureAwait(false);
            LetStoreGo();
        }
        finally
        {
            _gathering.Release();
        }
    }

    private async ValueTask GatherAsync(CanonicalArena arena, int root, CancellationToken cancellationToken)
    {
        await AppendAsync(arena, root, cancellationToken).ConfigureAwait(false);
        StructStore store = _store!;
        long reserved = Reserved(store.CommittedBytes, store.Rows);
        if (reserved <= _held)
        {
            return;
        }

        // Written as a run while other work waits for memory, too, once the query holds its share.
        if (reserved <= _runBytes && (_memory is null || (_memory.CanGrow(reserved - _held) && _memory.TryGrow(reserved - _held))))
        {
            // Measured as it is let go: counted out alone, each run written had the process take the query's own rows for the
            // rest of its memory, and leave its questions that much less.
            _memory?.Measure(reserved - _held);
            _held = reserved;
            return;
        }

        await WriteRunAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The rows of node <paramref name="root"/> appended to the store. Refused memory, the rows before them are written as a
    /// run, their store let go, and they are appended to one of their own, once what it held and the block refused are there.
    /// </summary>
    private async ValueTask AppendAsync(CanonicalArena arena, int root, CancellationToken cancellationToken)
    {
        MemoryStep? step = null;
        bool alone = false;
        try
        {
            while (true)
            {
                StructStore store = Store();
                int before = store.Rows;
                try
                {
                    using QueryMemory.AttemptAccount.Attempt? trying = Tries(alone);
                    StoreRows.Append(store, arena, root, validated: true);
                    store.Commit();
                    return;
                }
                catch (VortexMemoryException refused) when (_memory is { } memory && refused.Asked > 0 && !alone)
                {
                    long held = memory.BlocksHeld;
                    store.Truncate(before);
                    await WriteRunAsync(cancellationToken).ConfigureAwait(false);
                    LetStoreGo();
                    step ??= memory.Step();
                    step.Refused(Math.Max(0, held - memory.BlocksHeld), refused.Asked);
                    alone = !await step.HoldAsync(step.Asked, cancellationToken, writes: true).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            step?.Dispose();
        }
    }

    /// <summary>
    /// The rows in order, a batch of the delivered columns at a time: sorted in memory when no run was
    /// written, merged from the runs otherwise, the rows gathered last written as one more.
    /// </summary>
    internal async ValueTask<IAsyncEnumerator<RecordBatch>> SortedAsync(CancellationToken cancellationToken)
    {
        _sorting = true;
        if (_runs.Count == 0)
        {
            return new InMemory(this, cancellationToken);
        }

        if (_store is { Rows: > 0 })
        {
            await WriteRunAsync(cancellationToken).ConfigureAwait(false);
        }

        await CascadeAsync(cancellationToken).ConfigureAwait(false);
        Merge merge = new Merge(this, 0, _runs.Count, MergeRows, whole: false, cancellationToken);
        try
        {
            merge.Open();
        }
        catch
        {
            await merge.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return merge;
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _gathering.Dispose();
        LetStoreGo();
        LetCursorsGo();

        // A run the system keeps stays reserved: its bytes are on the disk until a sort's sweep takes them.
        long kept = _kept;
        foreach (Run run in _runs)
        {
            kept += run.Delete();
        }

        if (_session.Options.ScratchBudget is { } budget)
        {
            budget.Release(Math.Max(0, _scratch - kept));
        }

        _scratch = 0;
        _runs.Clear();
        return ValueTask.CompletedTask;
    }

    /// <summary>What a store of rows of <paramref name="bytes"/> holds at most: its buffers grown by doubling, and a position and a bit a key column for each row.</summary>
    private long Reserved(long bytes, int rows) => (2 * bytes) + ((long)rows * sizeof(int)) + ((long)rows * _keys.Length / 8);

    private StructStore Store()
    {
        if (_store is not null)
        {
            return _store;
        }

        VortexSessionOptions options = _session.Options;
        _store = (StructStore)ColumnStores.Create(_dtype, Account, options.Extensions);
        _arena = new CanonicalArena(64, Account);
        return _store;
    }

    /// <summary>The positions of the rows of <paramref name="root"/> in the chain's order, ties in the order they came; the order of the first key over them.</summary>
    private (Block<int> Positions, ColumnOrder First) Ranked(CanonicalArena arena, int root, int rows, CancellationToken cancellationToken)
    {
        ColumnOrder[] chain = new ColumnOrder[_keys.Length + 1];
        for (int k = 0; k < _keys.Length; k++)
        {
            int node = FilterEvaluator.Resolve(arena, root, _keys[k].Field, rows);
            chain[k] = ColumnOrder.For(arena, node, _keys[k].Type, _keys[k].Descending);
        }

        chain[^1] = ColumnOrder.Positions;
        Block<int> positions = Blocks.Rent<int>(rows);
        for (int i = 0; i < rows; i++)
        {
            positions[i] = i;
        }

        // Keys of 64 bits where every column of the order gives them, sorted by radix, stable, so that the positions, in
        // their first order, break ties as the last of the chain would; comparisons otherwise, or where the query's
        // budget does not grant the keys.
        if (!GroupSort.TrySortByKeys(positions, rows, chain[..^1], _memory, cancellationToken))
        {
            GroupSort.Sort(positions, rows, new ChainOrder(chain), long.MaxValue, memory: null, cancellationToken);
        }

        return (positions, chain[0]);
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
    /// The store's rows sorted and written to the scratch, the store emptied and what it held given back: a run, or, of rows
    /// enough for each, a run a lane, of consecutive rows each, in the order the rows came in.
    /// </summary>
    private async ValueTask WriteRunAsync(CancellationToken cancellationToken)
    {
        StructStore store = _store!;
        CanonicalArena arena = _arena!;
        int rows = store.Rows;
        if (rows == 0)
        {
            return;
        }

        // Under the host's scratch budget, the runs reserved at what their rows hold before they are written,
        // then at the bytes they took once they are; all of it given back when the sort is disposed.
        ScratchBudget? budget = _session.Options.ScratchBudget;
        long reserved = _held;
        if (budget is not null && !budget.TryReserve(reserved))
        {
            throw GroupCore.ScratchExceeded(budget, "sort of a result", reserved);
        }

        _scratch += budget is null ? 0 : reserved;
        _rowBytes = Math.Max(_rowBytes, (store.CommittedBytes / rows) + 1);
        int parts = Math.Clamp(rows / LeastPartRows, 1, _session.Options.MaxDegreeOfParallelism);
        int run = _runs.Count;
        for (int p = 0; p < parts; p++)
        {
            // Blocks of a RunBlocks-th of the run, a chunk each, which the merge reads back one at a time.
            int count = Start(p + 1) - Start(p);
            _runs.Add(new Run(RunPath(_held), Math.Clamp(count / RunBlocks, LeastRunBlockRows, RunOptions.BlockRows)));
            _runs[^1].Add(count);
        }

        // Every lane reads the rows through the one root, over an arena of its own.
        int root = store.Build(arena, rows);
        byte[]?[] shared = new byte[parts][];
        await Execution.Lanes.ForAsync(
            _session.Lanes, parts, parts, async (p, token) => shared[p] = await WritePartAsync(root, Start(p), _runs[run + p], token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        long written = 0;
        for (int p = 0; p < parts; p++)
        {
            written += _runs[run + p].Bytes;
            if (shared[p] is { } starts)
            {
                _shared = _shared is null ? starts : _shared[.._shared.AsSpan().CommonPrefixLength(starts)];
            }
        }

        if (budget is not null)
        {
            if (written < reserved)
            {
                budget.Release(reserved - written);
            }
            else if (written > reserved && !budget.TryReserve(written - reserved))
            {
                throw GroupCore.ScratchExceeded(budget, "sort of a result", written - reserved);
            }

            _scratch += written - reserved;
        }

        store.Truncate(0);
        store.Commit();
        arena.ResetKeepingBlocks();
        _worn = true;
        _memory?.LetGo(_held);
        _held = 0;

        int Start(int part) => (int)((long)rows * part / parts);
    }

    /// <summary>
    /// Rows [<paramref name="start"/>, ...) of <paramref name="root"/>, the store's, as many as <paramref name="run"/> holds,
    /// sorted and written as that run, in its one file; what the texts of their first key start with (<see cref="SharedOf"/>).
    /// </summary>
    private async ValueTask<byte[]?> WritePartAsync(int root, int start, Run run, CancellationToken cancellationToken)
    {
        if (_memory is not { } memory)
        {
            return await WritePartAsync(null, root, start, run, cancellationToken).ConfigureAwait(false);
        }

        using MemoryStep step = memory.Step();
        bool alone = false;
        while (true)
        {
            using RunAccount account = AccountOfRun(memory, alone);
            long asked;
            try
            {
                return await WritePartAsync(account, root, start, run, cancellationToken).ConfigureAwait(false);
            }
            catch (VortexMemoryException refused) when (refused.Asked > 0 && !alone)
            {
                // The rows are the store's still, and the file its writer left unfinished is deleted: written again whole.
                asked = refused.Asked;
            }

            step.Refused(account.HeldRefused, asked);
            alone = !await step.HoldAsync(step.Asked, cancellationToken, writes: true).ConfigureAwait(false);
        }
    }

    /// <summary>One try of <see cref="WritePartAsync(int, int, Run, CancellationToken)"/>, its blocks and its writer's counted in <paramref name="account"/>.</summary>
    private async ValueTask<byte[]?> WritePartAsync(RunAccount? account, int root, int start, Run run, CancellationToken cancellationToken)
    {
        CanonicalArena arena = new CanonicalArena(64, (MemoryAccount?)account ?? Account);
        int rows = (int)run.Rows;
        int blockRows = run.BlockRows;
        Block<int> positions = default;
        try
        {
            // The positions in a block of the pool, given back once the run is written.
            (positions, ColumnOrder first) = Ranked(arena, CanonicalSlice.SliceAcross(_arena!, arena, root, start, rows), rows, cancellationToken);
            byte[]? shared = SharedOf(first, positions.AsSpan(0, rows));
            VortexFileWriter writer = RunWriter(run.Files[0].Path, blockRows, account);
            await using (writer.ConfigureAwait(false))
            {
                RecordBatch? batch = null;
                try
                {
                    for (int block = 0; block < rows; block += blockRows)
                    {
                        // The store's rows over an arena emptied for each batch: the run's rows are copied a
                        // block at a time, not twice whole, each block a chunk of its own, which a batch of
                        // many blocks written where it lies would not be.
                        cancellationToken.ThrowIfCancellationRequested();
                        int count = Math.Min(blockRows, rows - block);
                        batch?.Dispose();
                        arena.ResetKeepingBlocks();
                        int gathered = CanonicalFilter.Apply(arena, CanonicalSlice.SliceAcross(_arena!, arena, root, start, rows), positions.AsSpan(block, count));
                        batch = RecordBatch.Over(arena, gathered, 0, batch);
                        await WriteAsync(writer, batch, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    batch?.Dispose();
                }

                await writer.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }

            run.Written();
            return shared;
        }
        finally
        {
            Blocks.Return(positions);
            arena.Reset();
        }
    }

    /// <summary>
    /// A block of a run written, and handed to the file with those before it once they pass a sixteenth of the ceiling, a
    /// mebibyte at most. A writer hands nothing on until it is asked to: a run merged from the others was held whole until its
    /// end, 26 MiB of one under a budget of four.
    /// </summary>
    private async ValueTask WriteAsync(VortexFileWriter writer, RecordBatch block, CancellationToken cancellationToken)
    {
        await writer.WriteAsync(block, cancellationToken).ConfigureAwait(false);
        if (writer.UnflushedBytes >= Math.Min(1L << 20, _runBytes / 4))
        {
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>A writer of a run at <paramref name="path"/>, a chunk a block of <paramref name="blockRows"/> rows, its blocks counted in <paramref name="account"/>, which ends with it.</summary>
    private VortexFileWriter RunWriter(string path, int blockRows, RunAccount? account)
    {
        VortexFileWriter writer = VortexFileWriter.Create(path, _dtype, RunOptions with { BlockRows = blockRows, ChunkTargetBytes = 1 }, _session, account);
        writer.Declare(_schema);
        return writer;
    }

    /// <summary>
    /// The runs merged by levels until one merge reads them all at once (<see cref="FanIn"/>): each level merges consecutive
    /// groups of runs into one each, in order, so that rows of one key keep the order they came in, and writes the rows
    /// once; the runs it read are deleted as it ends, a run left alone at a level's end carried to the next. One level held
    /// a cursor, its block and its open file, for every run: past the hundreds, more than the budget, and more files than
    /// the process may open.
    /// </summary>
    private async ValueTask CascadeAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await WeighAsync(cancellationToken).ConfigureAwait(false);
            int count = _runs.Count;
            int fanIn = await HoldCursorsAsync(Math.Min(FanIn(), count), cancellationToken).ConfigureAwait(false);
            if (count <= fanIn)
            {
                return;
            }

            bool[] carried = new bool[count];
            for (int first = 0; first < count; first += fanIn)
            {
                int group = Math.Min(fanIn, count - first);
                if (group == 1)
                {
                    carried[first] = true;
                    _runs.Add(_runs[first]);
                    continue;
                }

                await MergeRunsAsync(first, group, cancellationToken).ConfigureAwait(false);
            }

            // The level's runs read go, the new ones, appended after them, take their places.
            ScratchBudget? budget = _session.Options.ScratchBudget;
            for (int r = 0; r < count; r++)
            {
                if (carried[r])
                {
                    continue;
                }

                // A run the system keeps stays reserved, its bytes on the disk, until the sort is disposed and after.
                long kept = _runs[r].Delete();
                if (budget is not null)
                {
                    budget.Release(_runs[r].Bytes - kept);
                    _scratch -= _runs[r].Bytes - kept;
                    _kept += kept;
                }
            }

            _runs.RemoveRange(0, count);
            LetCursorsGo();
        }
    }

    /// <summary>
    /// Holds what <paramref name="most"/> cursors keep that no account counts, until <see cref="LetCursorsGo"/>, or half as many,
    /// and half again, once nothing else goes on that would make their room: a merge of fewer runs writes their rows once
    /// more, where the cursors of sixteen took a mebibyte and a half past a budget that others filled. Two go past it in turn.
    /// </summary>
    /// <returns>The runs a merge may read at once.</returns>
    private async ValueTask<int> HoldCursorsAsync(int most, CancellationToken cancellationToken)
    {
        if (_memory is null)
        {
            return most;
        }

        using MemoryStep step = _memory.Step();
        int cursors = most;
        while (cursors > 2 && !await step.RoomAsync(cursors * _cursorBytes, cancellationToken).ConfigureAwait(false))
        {
            cursors = Math.Max(2, cursors / 2);
        }

        if (cursors <= 2)
        {
            _ = await step.HoldAsync(cursors * _cursorBytes, cancellationToken).ConfigureAwait(false);
        }

        _cursorsHeld = step.Ahead;
        _memory.Measure(_cursorsHeld);
        step.Keep();
        return cursors;
    }

    /// <summary>The cursors of a level of the merge, or of the last, are closed: what they held goes back.</summary>
    private void LetCursorsGo()
    {
        long held = _cursorsHeld;
        _cursorsHeld = 0;
        if (held > 0)
        {
            _memory!.LetGo(held);
        }
    }

    /// <summary>
    /// What a cursor holds that its account does not count, found on the largest of the runs' files: open, it keeps its tail
    /// and its layout. Sixty small runs held 8 MiB so under a budget of four.
    /// </summary>
    private async ValueTask WeighAsync(CancellationToken cancellationToken)
    {
        if (_memory is null)
        {
            return;
        }

        string? largest = null;
        long most = -1;
        foreach (Run run in _runs)
        {
            foreach (RunFile part in run.Files)
            {
                (largest, most) = part.Bytes > most ? (part.Path, part.Bytes) : (largest, most);
            }
        }

        VortexFile file = await _session.OpenAsync(largest!, RunOpening, cancellationToken).ConfigureAwait(false);
        await using (file.ConfigureAwait(false))
        {
            _cursorBytes = Math.Max(_cursorBytes, file.WeighWhole() + CursorBytes);
        }
    }

    /// <summary>
    /// The runs a merge reads at once: as many cursors as half of the ceiling holds, each with what it was weighed at
    /// (<see cref="WeighAsync"/>) and a block of the largest run's, beside the batch it builds, a quarter, and its reads; two
    /// at least. Unbounded with no memory, whose sort writes no run.
    /// </summary>
    private int FanIn()
    {
        if (_memory is null)
        {
            return int.MaxValue;
        }

        long block = 1;
        foreach (Run run in _runs)
        {
            block = Math.Max(block, run.BlockRows * (_rowBytes + sizeof(ulong)));
        }

        return (int)Math.Clamp(_memory.Ceiling / 2 / (block + _cursorBytes), 2, int.MaxValue);
    }

    /// <summary>
    /// Runs [<paramref name="first"/>, <paramref name="first"/> + <paramref name="count"/>) merged into one run appended to
    /// the runs, in blocks of the largest of theirs, so that a cursor over it holds no more than over them.
    /// </summary>
    private async ValueTask MergeRunsAsync(int first, int count, CancellationToken cancellationToken)
    {
        long bytes = 0;
        int blockRows = 0;
        for (int r = first; r < first + count; r++)
        {
            bytes += _runs[r].Bytes;
            blockRows = Math.Max(blockRows, _runs[r].BlockRows);
        }

        // Under the host's scratch budget, the run reserved at what the runs it merges took, then at what it took.
        ScratchBudget? budget = _session.Options.ScratchBudget;
        if (budget is not null && !budget.TryReserve(bytes))
        {
            throw GroupCore.ScratchExceeded(budget, "sort of a result", bytes);
        }

        _scratch += budget is null ? 0 : bytes;
        Run merged = new Run(RunPath(bytes), blockRows);
        _runs.Add(merged);
        using (Resumption again = new Resumption(_memory))
        {
            while (true)
            {
                using RunAccount? account = _memory is null ? null : AccountOfRun(_memory, again.Alone);
                long held;
                long asked;
                try
                {
                    await MergeRunsAsync(first, count, merged, account, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (VortexMemoryException refused) when (again.Can(refused))
                {
                    // Its merge waits for what its own blocks lack: what its writer lacked is waited for here, and the run
                    // merged again whole from those it reads.
                    held = account!.HeldRefused;
                    asked = refused.Asked;
                }

                merged.Delete();
                merged.Clear();
                await again.HoldAsync(held, asked, cancellationToken).ConfigureAwait(false);
            }
        }

        long written = merged.Bytes;
        if (budget is not null)
        {
            if (written < bytes)
            {
                budget.Release(bytes - written);
            }
            else if (written > bytes && !budget.TryReserve(written - bytes))
            {
                throw GroupCore.ScratchExceeded(budget, "sort of a result", written - bytes);
            }

            _scratch += written - bytes;
        }
    }

    /// <summary>One try of a merge of runs into <paramref name="merged"/>, its writers' blocks counted in <paramref name="account"/>.</summary>
    private async ValueTask MergeRunsAsync(int first, int count, Run merged, RunAccount? account, CancellationToken cancellationToken)
    {
        Merge merge = new Merge(this, first, count, merged.BlockRows, whole: true, cancellationToken);
        try
        {
            merge.Open();
            for (bool more = await merge.MoveNextAsync().ConfigureAwait(false); more;)
            {
                VortexFileWriter writer = RunWriter(merged.Add(0), merged.BlockRows, account);
                await using (writer.ConfigureAwait(false))
                {
                    // A block a batch, a chunk each, as the runs it reads were written.
                    long rows = 0;
                    for (int block = 0; more && block < RunBlocks; block++)
                    {
                        rows += merge.Current.RowCount;
                        await WriteAsync(writer, merge.Current, cancellationToken).ConfigureAwait(false);
                        more = await merge.MoveNextAsync().ConfigureAwait(false);
                    }

                    await writer.CompleteAsync(cancellationToken).ConfigureAwait(false);
                    merged.Written(rows);
                }
            }
        }
        finally
        {
            await merge.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What the files of a run of about <paramref name="bytes"/> are named by, in the session's scratch directory, never one in
    /// memory, keeping a tenth of its free space. The first run looks there for the runs a sort left a day ago or more, and deletes them.
    /// </summary>
    private string RunPath(long bytes)
    {
        if (_directory is null)
        {
            string directory = ScratchDirectories.Of(_session.Options.ScratchDirectory);
            if (GroupCore.InMemory(directory))
            {
                throw new VortexMemoryException(
                    $"The sort needs to write runs, and its scratch directory {directory} lies on a file system in memory, which would take the memory the runs give back. Give its session a ScratchDirectory on a disk.");
            }

            _directory = directory;
            SweepLeftovers(directory);
        }

        if (GroupCore.Free(_directory) is long free && free - bytes < free / 10)
        {
            throw new VortexMemoryException($"The sort needs to write a run of {bytes:N0} bytes, and its scratch directory {_directory} keeps too little free space.");
        }

        return Path.Combine(_directory, $"{RunPrefix}{Environment.ProcessId}-{Guid.NewGuid():N}");
    }

    /// <summary>
    /// Deletes the runs left in <paramref name="directory"/> a day ago or more: a process that died with its sorts, or a run the
    /// system kept, open on a system that will not delete an open file. A sort runs for minutes, never a day.
    /// </summary>
    private static void SweepLeftovers(string directory)
    {
        try
        {
            foreach (string left in System.IO.Directory.EnumerateFiles(directory, RunPrefix + "*.vortex"))
            {
                if (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(left) > LeftFor)
                {
                    Leftovers.TryDelete(left, "sort.sweep");
                }
            }
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            VortexTelemetry.LeftBehind(refused, "sort.sweep");
        }
    }

    private void LetStoreGo()
    {
        _store?.Release();
        _arena?.Reset();
        _store = null;
        _arena = null;
        _worn = false;
        _memory?.LetGo(_held);
        _held = 0;
    }

    /// <summary>
    /// The delivered columns of <paramref name="root"/>'s rows [<paramref name="start"/>, <paramref name="start"/> +
    /// <paramref name="count"/>) appended to <paramref name="into"/>, cut through <paramref name="cut"/>; every column with
    /// <paramref name="whole"/>, into a store of the sort's own.
    /// </summary>
    private void Append(StructStore into, CanonicalArena arena, int root, int start, int count, CanonicalArena cut, bool whole = false)
    {
        cut.ResetKeepingBlocks();
        int window = CanonicalSlice.SliceAcross(arena, cut, root, start, count);
        if (whole)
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

    /// <summary>A file of a run: its rows, and its bytes once written.</summary>
    private readonly record struct RunFile(string Path, long Rows, long Bytes);

    /// <summary>
    /// Rows in order, in files read one after the other, each in blocks of <paramref name="blockRows"/> rows and named by
    /// <paramref name="name"/> and its number.
    /// </summary>
    private sealed class Run(string name, int blockRows)
    {
        internal List<RunFile> Files { get; } = [];

        internal int BlockRows { get; } = blockRows;

        internal long Rows { get; private set; }

        internal long Bytes { get; private set; }

        /// <summary>One more file, of <paramref name="rows"/> rows, about to be written: its path.</summary>
        internal string Add(long rows)
        {
            Files.Add(new RunFile(string.Create(CultureInfo.InvariantCulture, $"{name}.{Files.Count}.vortex"), rows, 0));
            Rows += rows;
            return Files[^1].Path;
        }

        /// <summary>The last file is written, whole, and holds <paramref name="more"/> rows past those it was added with.</summary>
        internal void Written(long more = 0)
        {
            long bytes = new System.IO.FileInfo(Files[^1].Path).Length;
            Files[^1] = Files[^1] with { Rows = Files[^1].Rows + more, Bytes = bytes };
            Rows += more;
            Bytes += bytes;
        }

        /// <summary>Its files deleted; the bytes of those the system keeps.</summary>
        internal long Delete()
        {
            long kept = 0;
            foreach (RunFile file in Files)
            {
                kept += Leftovers.TryDelete(file.Path, "sort.run") ? 0 : file.Bytes;
            }

            return kept;
        }

        /// <summary>Its files forgotten, for it to be written again.</summary>
        internal void Clear()
        {
            Files.Clear();
            Rows = Bytes = 0;
        }
    }

    /// <summary>The rows of a sort that wrote no run: sorted in its store, delivered a batch at a time.</summary>
    private sealed class InMemory(ExternalSort sort, CancellationToken cancellationToken) : IAsyncEnumerator<RecordBatch>
    {
        private StructStore? _out;
        private CanonicalArena? _outArena;
        private CanonicalArena? _cut;
        private RecordBatch? _current;
        private Block<int> _positions;
        private int _rows;
        private int _next;
        private readonly Resumption _again = new Resumption(sort._memory);

        public RecordBatch Current => _current ?? throw new InvalidOperationException("The stream has no current batch.");

        [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
        public async ValueTask<bool> MoveNextAsync()
        {
            // The batch before is its reader's no more.
            _current?.Dispose();
            while (true)
            {
                try
                {
                    using QueryMemory.AttemptAccount.Attempt? trying = sort.Tries(_again.Alone);
                    bool any = Next();
                    _again.Built();
                    return any;
                }
                catch (VortexMemoryException refused) when (_again.Can(refused))
                {
                    // The rows gathered stay: the batch alone is built again, from its first row.
                    long held = _again.Held;
                    LetBatchGo();
                    await _again.HoldAsync(held, refused.Asked, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private bool Next()
        {
            StructStore store = sort.Store();
            CanonicalArena arena = sort._arena!;
            arena.ResetKeepingBlocks();
            _rows = store.Rows;
            if (_next >= _rows)
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            int root = store.Build(arena, _rows);
            if (_positions.Length == 0)
            {
                (_positions, _) = sort.Ranked(arena, root, _rows, cancellationToken);
            }

            _out ??= (StructStore)ColumnStores.Create(sort._deliveredType, sort.Account, sort._session.Options.Extensions);
            _outArena ??= new CanonicalArena(64, sort.Account);
            _cut ??= new CanonicalArena(64, sort.Account);

            // The gathered rows are copied into the batch's store: the sort's arena is built again for the next batch.
            int count = Math.Min(sort._batchRows, _rows - _next);
            int gathered = CanonicalFilter.Apply(arena, root, _positions.AsSpan(_next, count));
            _out.Truncate(0);
            sort.Append(_out, arena, gathered, 0, count, _cut);
            _outArena.ResetKeepingBlocks();
            _current = RecordBatch.Over(_outArena, _out.Build(_outArena, count), _next, _current);
            _next += count;
            return true;
        }

        private void LetBatchGo()
        {
            _out?.Release();
            _out = null;
            _outArena?.Reset();
            _cut?.Reset();
            sort._arena?.Reset();
        }

        public ValueTask DisposeAsync()
        {
            _current?.Dispose();
            LetBatchGo();
            Blocks.Return(_positions);
            _positions = default;
            _again.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// What a batch of sorted rows, or a run merged from others, is built again under once memory was refused it: what it held
    /// then and the block refused, waited for in the budget's line (<see cref="MemoryStep"/>), then kept for its blocks, which
    /// draw on it first.
    /// </summary>
    private sealed class Resumption(QueryMemory? memory) : IDisposable
    {
        private long _reserved;
        private long _asked;
        private bool _alone;

        /// <summary>Whether nothing else goes on that would make the room refused: what is built again is refused nothing.</summary>
        internal bool Alone => _alone;

        /// <summary>What the query's blocks hold.</summary>
        internal long Held => memory?.BlocksHeld ?? 0;

        /// <summary>
        /// Whether waiting may give what <paramref name="refused"/> lacked: not for a full scratch, nor for what was refused
        /// again while nothing else went on that would make room.
        /// </summary>
        internal bool Can(VortexMemoryException refused) => memory is not null && refused.Asked > 0 && !_alone;

        /// <summary>Waits for the <paramref name="held"/> bytes given back since the block of <paramref name="refused"/> bytes was refused, and for that block.</summary>
        internal async ValueTask HoldAsync(long held, long refused, CancellationToken cancellationToken)
        {
            if (memory is null)
            {
                return;
            }

            GiveBack();

            // No step but while it waits: what is built again may wait in a step of its own.
            using MemoryStep step = memory.Step();
            _asked = Math.Max(_asked, held) + refused;
            if (!await step.HoldAsync(_asked, cancellationToken).ConfigureAwait(false))
            {
                _alone = true;
                memory.First(1);
            }

            _reserved = step.Ahead;
            memory.Measure(_reserved);
            step.Keep();
        }

        /// <summary>What was refused memory is built: what was held for it is kept for the next.</summary>
        internal void Built()
        {
            _asked = 0;
            if (_alone)
            {
                _alone = false;
                memory!.First(-1);
            }
        }

        private void GiveBack()
        {
            long reserved = _reserved;
            _reserved = 0;
            if (reserved > 0)
            {
                memory!.LetGo(reserved);
            }
        }

        public void Dispose()
        {
            Built();
            GiveBack();
        }
    }

    /// <summary>
    /// The runs [<paramref name="first"/>, <paramref name="first"/> + <paramref name="count"/>) merged: a cursor a run, a
    /// block of it at a time, in a tree of losers by the row each stands on, ties to the earlier run, <paramref name="most"/> rows
    /// a batch. The delivered columns, or with <paramref name="whole"/> every column, for a run of a level of the merge.
    /// </summary>
    /// <remarks>
    /// A batch's rows are chosen first, the cursor each comes from noted; each block's rows then go to the batch's store in
    /// one stretch, and every column is put in the rows' order at once. Copied as they were chosen, a stretch of one run at a
    /// time, they were a cut and a copy of each column for nearly every row of a key in no order.
    /// </remarks>
    private sealed class Merge(ExternalSort sort, int first, int count, int most, bool whole, CancellationToken cancellationToken) : IAsyncEnumerator<RecordBatch>
    {
        /// <summary>The rows in a row a run gives before its stretch is looked for rather than walked.</summary>
        private const int Stretch = 4;

        // The cursors, a run's each; the word of the row each stands on (ColumnOrder.Leads), the greatest past its run's end; and
        // the tree over them: at 0 the cursor whose row comes first, at each other node the one that lost there to a row before
        // its own, the node above cursor i being (i + count) / 2.
        private readonly Cursor[] _cursors = new Cursor[count];
        private readonly ulong[] _leads = new ulong[count];
        private readonly int[] _tree = new int[count];
        private int _live;
        private StructStore? _out;
        private CanonicalArena? _outArena;
        private CanonicalArena? _cut;
        private RecordBatch? _current;
        private long _delivered;

        // Where each run stood as the batch began, and whether the cursors are to be put back there: memory was refused since,
        // and they gave back all they held.
        private readonly long[] _from = new long[count];
        private readonly Resumption _again = new Resumption(sort._memory);
        private bool _away = true;

        // The batch being built: for each of its rows the number of the block it comes from, then its place in the store; where
        // the rows of each numbered block start in the store; and the rows in the store.
        private Block<int> _places;
        private readonly List<int> _starts = [];
        private int _staged;

        public RecordBatch Current => _current ?? throw new InvalidOperationException("The stream has no current batch.");

        /// <summary>A cursor made for each run, whose room the sort holds (<see cref="HoldCursorsAsync"/>).</summary>
        internal void Open()
        {
            _outArena = new CanonicalArena(64, sort.Account);
            _cut = new CanonicalArena(64, sort.Account);
            _places = Blocks.RentOn<int>(sort._memory, most);
            for (int c = 0; c < _cursors.Length; c++)
            {
                _cursors[c] = new Cursor(sort, sort._runs[first + c], first + c, cancellationToken);
            }
        }

        /// <summary>Each cursor on the row its run stood on as the batch began, the first of all to start with.</summary>
        private async ValueTask SeatAsync()
        {
            _out = (StructStore)ColumnStores.Create(whole ? sort._dtype : sort._deliveredType, sort.Account, sort._session.Options.Extensions);
            _live = 0;
            for (int c = 0; c < _cursors.Length; c++)
            {
                Cursor cursor = _cursors[c];
                await cursor.StandAsync(_from[c]).ConfigureAwait(false);
                _live += cursor.Batch is null ? 0 : 1;
                _leads[c] = cursor.Lead;
            }

            // Each cursor climbs until a node no other reached, which keeps it: the last up is the first of all.
            _tree.AsSpan().Fill(-1);
            for (int c = 0; c < _tree.Length; c++)
            {
                Climb(c);
            }

            _away = false;
        }

        [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
        public async ValueTask<bool> MoveNextAsync()
        {
            _current?.Dispose();
            for (int c = 0; c < _from.Length && !_away; c++)
            {
                _from[c] = _cursors[c].Position;
            }

            while (true)
            {
                try
                {
                    using QueryMemory.AttemptAccount.Attempt? trying = sort.Tries(_again.Alone);
                    if (_away)
                    {
                        await SeatAsync().ConfigureAwait(false);
                    }

                    bool any = await NextAsync().ConfigureAwait(false);
                    _again.Built();
                    return any;
                }
                catch (VortexMemoryException refused) when (_again.Can(refused))
                {
                    // Every block of the runs goes back, and the batch starts again from the rows they stood on.
                    long held = _again.Held;
                    await LetGoAsync().ConfigureAwait(false);
                    await _again.HoldAsync(held, refused.Asked, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>What the merge holds given back, its runs still open.</summary>
        private async ValueTask LetGoAsync()
        {
            _away = true;
            foreach (Cursor cursor in _cursors)
            {
                if (cursor is not null)
                {
                    await cursor.LeaveAsync().ConfigureAwait(false);
                }
            }

            _out?.Release();
            _out = null;
            _outArena?.Reset();
            _cut?.Reset();
        }

        [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
        private async ValueTask<bool> NextAsync()
        {
            _out!.Truncate(0);
            _starts.Clear();
            _staged = 0;
            int rows = 0;
            while (rows < most && _live > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                rows = Choose(rows);
                int leaf = _tree[0];
                Cursor top = _cursors[leaf];
                if (top.Row < top.Rows)
                {
                    continue;
                }

                // Its block's rows are taken before the next block takes their place.
                Stage(top);
                if (!await top.NextBatchAsync().ConfigureAwait(false))
                {
                    _live--;
                }

                _leads[leaf] = top.Lead;
                Climb(leaf);
            }

            if (rows == 0)
            {
                return false;
            }

            foreach (Cursor cursor in _cursors)
            {
                Stage(cursor);
            }

            CanonicalArena arena = _outArena!;
            arena.ResetKeepingBlocks();
            int root = _out.Build(arena, rows);
            if (Place(rows))
            {
                root = CanonicalFilter.Apply(arena, root, _places.AsSpan(0, rows));
            }

            _current = RecordBatch.Over(arena, root, _delivered, _current);
            _delivered += rows;
            return true;
        }

        /// <summary>
        /// The next rows of the batch, <paramref name="rows"/> chosen before them, until it is full or the first cursor's block
        /// ends; how many it has then.
        /// </summary>
        private int Choose(int rows)
        {
            Span<int> places = _places.AsSpan(0, most);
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
            return x.Batch is not null && (y.Batch is null || Compare(x, x.Row, y, y.Row) < 0);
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

        /// <summary>The rows of <paramref name="cursor"/>'s block chosen for the batch appended to its store, in one stretch.</summary>
        private void Stage(Cursor cursor)
        {
            if (cursor.Number < 0)
            {
                return;
            }

            int rows = cursor.Row - cursor.Taken;
            _starts[cursor.Number] = _staged;
            sort.Append(_out!, cursor.Batch!.Arena, cursor.Batch.RootIndex, cursor.Taken, rows, _cut!, whole);
            _staged += rows;
            cursor.Taken = cursor.Row;
            cursor.Number = -1;
        }

        /// <summary>The number of each row's block made its place in the store, a block's rows chosen in their order; whether any row lies elsewhere than where it goes.</summary>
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

        public async ValueTask DisposeAsync()
        {
            _current?.Dispose();
            await LetGoAsync().ConfigureAwait(false);
            foreach (Cursor cursor in _cursors)
            {
                if (cursor is not null)
                {
                    await cursor.DisposeAsync().ConfigureAwait(false);
                }
            }

            Blocks.Return(sort._memory, _places);
            _places = default;
            _again.Dispose();
        }

        /// <summary>
        /// Row <paramref name="a"/> of <paramref name="x"/>'s batch against row <paramref name="b"/> of <paramref name="y"/>'s,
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
    /// A run read a batch at a time, one of its files open: the batch it stands in, its row there, and the orders of the
    /// chain's columns over it.
    /// </summary>
    private sealed class Cursor(ExternalSort sort, Run run, int ordinal, CancellationToken cancellationToken) : IAsyncDisposable
    {
        private IAsyncEnumerator<RecordBatch>? _batches;

        // The file open, its number among the run's, -1 for none, and the row of it the batches are read from.
        private VortexFile? _file;
        private int _number = -1;
        private long _start;

        // The run's row its batch starts at.
        private long _first;

        internal int Ordinal { get; } = ordinal;

        /// <summary>The run's row it stands on, the count of them past its last.</summary>
        internal long Position => Batch is null ? run.Rows : _first + Row;

        internal RecordBatch? Batch { get; private set; }

        internal int Row { get; set; }

        internal int Rows { get; private set; }

        internal ColumnOrder[] Orders { get; } = new ColumnOrder[sort._keys.Length];

        /// <summary>The first column's words over the batch's rows (<see cref="ColumnOrder.Leads"/>).</summary>
        internal Block<ulong> Leads { get; private set; }

        /// <summary>The word of the row it stands on, the greatest past the run's last.</summary>
        internal ulong Lead => Batch is null ? ulong.MaxValue : Leads[Row];

        /// <summary>The first of the batch's rows no batch of the merge took.</summary>
        internal int Taken { get; set; }

        /// <summary>The batch's number among those the merge's batch takes rows of, -1 for none.</summary>
        internal int Number { get; set; } = -1;

        /// <summary>The cursor put on row <paramref name="row"/> of its run, or past its last, from the start of the block that holds it.</summary>
        internal async ValueTask StandAsync(long row)
        {
            if (row >= run.Rows)
            {
                return;
            }

            // The file that holds the row, and the block of it.
            int number = 0;
            long before = 0;
            while (row - before >= run.Files[number].Rows)
            {
                before += run.Files[number++].Rows;
            }

            await OpenAsync(number).ConfigureAwait(false);
            long into = row - before;
            _start = into - (into % run.BlockRows);
            Batch = null;
            Rows = 0;
            _first = before + _start;
            if (await NextBatchAsync().ConfigureAwait(false))
            {
                Row = Taken = (int)(into - _start);
            }
        }

        /// <summary>File <paramref name="number"/> of the run opened, the one open before it closed.</summary>
        private async ValueTask OpenAsync(int number)
        {
            if (number == _number)
            {
                return;
            }

            await LeaveAsync().ConfigureAwait(false);
            _number = -1;
            if (_file is { } file)
            {
                _file = null;
                await file.DisposeAsync().ConfigureAwait(false);
            }

            _file = await sort._session.OpenAsync(run.Files[number].Path, RunOpening, cancellationToken).ConfigureAwait(false);
            _number = number;
            _start = 0;
        }

        /// <summary>The batches' stream let go, and the batch the cursor stands in with it.</summary>
        internal async ValueTask LeaveAsync()
        {
            Batch = null;
            Number = -1;
            if (_batches is { } batches)
            {
                _batches = null;
                await batches.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>The run's next batch, its orders made over it; false past its last.</summary>
        internal async ValueTask<bool> NextBatchAsync()
        {
            while (true)
            {
                // A block of the run at a time, decoded on demand on one lane, under the sort's question: a cursor that decoded
                // ahead held several of the run's splits, and the runs together ten times the sort's budget.
                if (_batches is null)
                {
                    ScanSpec spec = new ScanSpec
                    {
                        Options = ScanOptions.Default with { BatchRows = run.BlockRows, DegreeOfParallelism = 1, Prefetch = 0 },
                        Rows = _start == 0 ? null : new RowRange(_start, _file!.RowCount),
                    };
                    _batches = _file!.ScanSource.Rows.BatchesAsync(sort._memory is { } memory ? spec.Under(memory) : spec, new ScanCounters())
                        .GetAsyncEnumerator(cancellationToken);
                }

                while (await _batches.MoveNextAsync().ConfigureAwait(false))
                {
                    if (_batches.Current is { RowCount: > 0 } batch)
                    {
                        Stand(batch);
                        return true;
                    }
                }

                if (_number + 1 == run.Files.Count)
                {
                    break;
                }

                await OpenAsync(_number + 1).ConfigureAwait(false);
            }

            Batch = null;
            return false;
        }

        /// <summary>The cursor on the first row of <paramref name="batch"/>, the one after its own, whose orders it makes.</summary>
        private void Stand(RecordBatch batch)
        {
            _first += Rows;
            Batch = batch;
            Row = 0;
            Taken = 0;
            Rows = batch.RowCount;
            for (int k = 0; k < Orders.Length; k++)
            {
                int node = FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, sort._keys[k].Field, Rows);
                Orders[k] = ColumnOrder.For(batch.Arena, node, sort._keys[k].Type, sort._keys[k].Descending);
            }

            if (Leads.Length < Rows)
            {
                Block<ulong> longer = Blocks.Rent<ulong>(Rows);
                Blocks.Return(Leads);
                Leads = longer;
            }

            Orders[0].Leads(Leads.AsSpan(0, Rows), sort._shared?.Length ?? 0);
        }

        public async ValueTask DisposeAsync()
        {
            if (_batches is not null)
            {
                await _batches.DisposeAsync().ConfigureAwait(false);
            }

            if (_file is not null)
            {
                await _file.DisposeAsync().ConfigureAwait(false);
            }

            Blocks.Return(Leads);
            Leads = default;
        }
    }
}
