using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.IO;
using Vorticity.Layouts;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// Rows of a result set aside on the scratch in the order they come, for a reader that stopped reading: written a file at a
/// time, each deleted once read back, a block of one in memory at a time.
/// </summary>
/// <remarks>
/// It gives memory back, so it waits for none: what it gathers a file in is a small part of the budget, counted whatever the
/// budget holds. Where the scratch takes no more, the rows not written stay in memory, and are read back after the others.
/// </remarks>
internal sealed class RowsAside : IAsyncDisposable
{
    /// <summary>The blocks of a file, each read back alone.</summary>
    private const int FileBlocks = 4;

    /// <summary>The fewest rows of a block.</summary>
    private const int LeastBlockRows = 1_024;

    /// <summary>The most bytes of rows gathered for a file.</summary>
    private const long MostFileBytes = 16L << 20;

    /// <summary>The fewest bytes of rows gathered for a file.</summary>
    private const long LeastFileBytes = 64L << 10;

    private readonly VortexSession _session;
    private readonly VortexSchema _schema;
    private readonly QueryMemory _memory;
    private readonly RunPaths _paths;
    private readonly DType _dtype;
    private readonly int _batchRows;
    private readonly long _fileBytes;
    private readonly Queue<(string Path, long Bytes, int BlockRows)> _files = [];
    private StructStore? _store;
    private CanonicalArena? _arena;
    private long _held;
    private bool _full;

    // The file read, the stream of its blocks, and the rows given of those never written.
    private VortexFile? _file;
    private IAsyncEnumerator<RecordBatch>? _blocks;
    private RecordBatch? _kept;
    private int _given;

    /// <param name="session">The session whose scratch directory and writer the rows go through.</param>
    /// <param name="schema">The rows' columns.</param>
    /// <param name="memory">What the rows are counted under until they are written, and as they are read back.</param>
    /// <param name="batchRows">The most rows of a batch read back.</param>
    internal RowsAside(VortexSession session, VortexSchema schema, QueryMemory memory, int batchRows)
    {
        _session = session;
        _schema = schema;
        _memory = memory;
        _batchRows = batchRows;
        _paths = new RunPaths(session.Options);
        _dtype = VortexTypes.ToDType(schema, new DTypeArena());
        _fileBytes = Math.Clamp(memory.Ceiling / 16, LeastFileBytes, MostFileBytes);
    }

    /// <summary>The rows of <paramref name="batch"/> set aside after those before; false once the scratch takes no more, the rows kept in memory.</summary>
    internal async ValueTask<bool> AddAsync(RecordBatch batch, CancellationToken cancellationToken)
    {
        if (_store is null)
        {
            MemoryAccount account = _memory.Account;
            _store = (StructStore)ColumnStores.Create(_dtype, account, _session.Options.Extensions);
            _arena = new CanonicalArena(64, account);
        }

        StoreRows.Append(_store, batch.Arena, batch.RootIndex, validated: true);
        _store.Commit();
        long bytes = _store.CommittedBytes;
        if (bytes > _held)
        {
            _memory.HoldOn(bytes - _held);
            _held = bytes;
        }

        return bytes < _fileBytes || await WriteAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The rows gathered last written too, and what they lay in let go; false when the scratch does not take them.</summary>
    internal async ValueTask<bool> CompleteAsync(CancellationToken cancellationToken)
    {
        bool written = await WriteAsync(cancellationToken).ConfigureAwait(false);
        if (written)
        {
            LetStoreGo();
        }

        return written;
    }

    /// <summary>The next rows set aside, in their order, valid until the next are asked for; null past the last.</summary>
    internal async ValueTask<RecordBatch?> NextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_blocks is { } blocks)
            {
                if (await blocks.MoveNextAsync().ConfigureAwait(false))
                {
                    if (blocks.Current.RowCount > 0)
                    {
                        return blocks.Current;
                    }

                    continue;
                }

                await LetFileGoAsync().ConfigureAwait(false);
            }

            if (!_files.TryPeek(out (string Path, long Bytes, int BlockRows) next))
            {
                return NextKept();
            }

            _file = await _session.OpenAsync(next.Path, ExternalSort.RunOpening, cancellationToken).ConfigureAwait(false);
            ScanSpec spec = new ScanSpec { Options = ScanOptions.Default with { BatchRows = next.BlockRows, DegreeOfParallelism = 1, Prefetch = 0 } };
            _blocks = _file.ScanSource.Rows.BatchesAsync(spec.Under(_memory), new ScanCounters()).GetAsyncEnumerator(cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _kept?.Dispose();
        await LetFileGoAsync().ConfigureAwait(false);
        while (_files.TryDequeue(out (string Path, long Bytes, int BlockRows) left))
        {
            Delete(left.Path, left.Bytes);
        }

        LetStoreGo();
    }

    /// <summary>The rows gathered written as a file, the store emptied; false, the rows left in it, when the scratch does not take them.</summary>
    private async ValueTask<bool> WriteAsync(CancellationToken cancellationToken)
    {
        if (_full || _store is not { Rows: > 0 } store)
        {
            return !_full;
        }

        ScratchBudget? budget = _session.Options.ScratchBudget;
        long reserved = _held;
        if (budget is not null && !budget.TryReserve(reserved))
        {
            _full = true;
            return false;
        }

        int blockRows = Math.Min(Math.Max(LeastBlockRows, (store.Rows + FileBlocks - 1) / FileBlocks), Math.Min(_batchRows, ExternalSort.RunOptions.BlockRows));
        string path = string.Empty;
        long bytes;
        try
        {
            path = _paths.New(reserved) + ".vortex";
            await WriteAsync(store, path, blockRows, cancellationToken).ConfigureAwait(false);
            bytes = new FileInfo(path).Length;
            _full = bytes > reserved && budget is not null && !budget.TryReserve(bytes - reserved);
        }
        catch (Exception refused) when (refused is VortexMemoryException or IOException or UnauthorizedAccessException)
        {
            _full = true;
            bytes = reserved;
        }

        if (_full)
        {
            Delete(path, reserved);
            return false;
        }

        if (bytes < reserved)
        {
            budget?.Release(reserved - bytes);
        }

        _files.Enqueue((path, bytes, blockRows));
        store.Truncate(0);
        store.Commit();
        _arena!.ResetKeepingBlocks();
        return true;
    }

    private async ValueTask WriteAsync(StructStore store, string path, int blockRows, CancellationToken cancellationToken)
    {
        using RunAccount account = new RunAccount(QueryMemoryBudget.JobsOf(_session), _memory.Attempts());
        CanonicalArena arena = _arena!;
        arena.ResetKeepingBlocks();
        int rows = store.Rows;
        int root = store.Build(arena, rows);
        CanonicalArena cut = new CanonicalArena(64, account);
        RecordBatch? block = null;
        try
        {
            VortexFileWriter writer = VortexFileWriter.Create(
                path, _dtype, ExternalSort.RunOptions with { BlockRows = blockRows, ChunkTargetBytes = 1 }, _session, account);
            await using (writer.ConfigureAwait(false))
            {
                writer.Declare(_schema);
                for (int start = 0; start < rows; start += blockRows)
                {
                    // A chunk a block, handed to the file before the next is written.
                    block?.Dispose();
                    cut.ResetKeepingBlocks();
                    int count = Math.Min(blockRows, rows - start);
                    block = RecordBatch.Over(cut, CanonicalSlice.SliceAcross(arena, cut, root, start, count), 0, block);
                    await writer.WriteAsync(block, cancellationToken).ConfigureAwait(false);
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                await writer.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            block?.Dispose();
            cut.Reset();
        }
    }

    /// <summary>The next of the rows the scratch did not take, a batch of them at most.</summary>
    private RecordBatch? NextKept()
    {
        _kept?.Dispose();
        if (_store is not { } store || _given == store.Rows)
        {
            return null;
        }

        CanonicalArena arena = _arena!;
        arena.ResetKeepingBlocks();
        int count = Math.Min(_batchRows, store.Rows - _given);
        int root = store.Build(arena, store.Rows);
        _kept = RecordBatch.Over(arena, count == store.Rows ? root : CanonicalSlice.SliceAcross(arena, arena, root, _given, count), _given, _kept);
        _given += count;
        return _kept;
    }

    /// <summary>The file read closed and deleted.</summary>
    private async ValueTask LetFileGoAsync()
    {
        if (_blocks is not null)
        {
            await _blocks.DisposeAsync().ConfigureAwait(false);
            _blocks = null;
        }

        if (_file is { } file)
        {
            _file = null;
            await file.DisposeAsync().ConfigureAwait(false);
            (string path, long bytes, _) = _files.Dequeue();
            Delete(path, bytes);
        }
    }

    /// <summary>The file at <paramref name="path"/> deleted, and its <paramref name="bytes"/> given back to the scratch budget, unless the system keeps it.</summary>
    private void Delete(string path, long bytes)
    {
        if (path.Length == 0 || Leftovers.TryDelete(path, "result.aside"))
        {
            _session.Options.ScratchBudget?.Release(bytes);
        }
    }

    private void LetStoreGo()
    {
        _store?.Release();
        _arena?.Reset();
        _store = null;
        _arena = null;
        if (_held > 0)
        {
            _memory.LetGo(_held);
            _held = 0;
        }
    }
}
