using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Paging;
using Vorticity.Scanning;

namespace Vorticity.Parquet.Reading;

/// <summary>
/// The batches of a Parquet file a scan reads, in a room of its question's work. The columns' readers go forward alone, so
/// that a batch the memory has no room for is not decoded again by them: the read ends, gives back all it holds, and begins
/// again at the first row not delivered (<see cref="ParquetBatches"/>), once there is room for all it lacked.
/// </summary>
/// <remarks>
/// A read the memory will never have the room for begins again narrower: on one lane, nothing read ahead of it, in windows of
/// half the bytes, then in batches of half the rows, as many times as it must, and stays so to its end.
/// </remarks>
internal sealed class ParquetScan : IAsyncEnumerator<RecordBatch>, IFilteredBatches
{
    private readonly ParquetFile _file;
    private readonly ScanSpec _spec;
    private readonly int[]? _columns;
    private readonly bool[] _groups;
    private readonly ScanCounters _metrics;
    private readonly bool _storage;
    private readonly CancellationToken _cancellationToken;

    // The work of a scan that serves no question, its caller's while it reads a batch.
    private readonly WorkOwner? _owner;
    private readonly Room _room;
    private Work.Visit _away;

    // The read under way, null when it is to begin, the first row it has yet to deliver, and how it reads.
    private ParquetBatches? _batches;
    private long _next;
    private ParquetReadShape _shape;
    private bool _disposed;

    /// <summary>
    /// The batches of <paramref name="columns"/>, or every field, in the row groups <paramref name="groups"/> marks; a variant
    /// as its group of the columns the file holds when <paramref name="storage"/>.
    /// </summary>
    internal ParquetScan(ParquetFile file, ScanSpec spec, int[]? columns, bool[] groups, ScanCounters metrics, CancellationToken cancellationToken, bool storage = false)
    {
        _file = file;
        _spec = spec;
        _columns = columns;
        _groups = groups;
        _metrics = metrics;
        _storage = storage;
        _cancellationToken = cancellationToken;
        _owner = spec.Work is null ? new WorkOwner(QueryMemoryBudget.Start(file.Session)) : null;
        _room = (spec.Work ?? _owner!.Work).OpenRoom();
        _next = spec.Rows?.Start ?? 0;
        _shape = new ParquetReadShape(ParquetBatches.RowsOf(spec), file.Options.MaxWindowBytes, IsNarrow: false);
    }

    public RecordBatch Current => _batches?.Current ?? throw new InvalidOperationException("The stream has no current batch.");

    /// <inheritdoc/>
    public Span<byte> Truths => _batches is { } batches ? batches.Truths : default;

    public async ValueTask<bool> MoveNextAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _away.Dispose();
        _away = default;
        while (true)
        {
            if (_batches is null && !await _room.FitAsync(_cancellationToken).ConfigureAwait(false))
            {
                Narrow();
                continue;
            }

            try
            {
                _batches ??= BeginAsync();
                if (!await _batches.MoveNextAsync().ConfigureAwait(false))
                {
                    return false;
                }

                RecordBatch batch = _batches.Current;
                _next = batch.StartRow + batch.RowCount;
                _room.Settle();
                _away = _owner?.Work.AtCaller() ?? default;
                return true;
            }
            catch (VortexMemoryException refused) when (refused.Asked > 0 && _room.IsRefused)
            {
                // Nothing is held while it waits.
                await EndAsync().ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _away.Dispose();
        try
        {
            await EndAsync().ConfigureAwait(false);
        }
        finally
        {
            _room.Dispose();
            _owner?.Dispose();
        }
    }

    /// <summary>The batches from the first row not delivered on.</summary>
    private ParquetBatches BeginAsync()
    {
        long start = _spec.Rows?.Start ?? 0;
        ScanSpec left = _next == start ? _spec : _spec with { Rows = new RowRange(_next, Math.Max(_next, _spec.Rows?.End ?? _file.RowCount)) };
        return new ParquetBatches(_file, left, _columns, _groups, _metrics, _room.Account, _shape, _cancellationToken, _storage);
    }

    /// <summary>The next read asks for less than the last one.</summary>
    /// <exception cref="VortexMemoryException">It reads a row at a time already.</exception>
    private void Narrow()
    {
        if (_shape.IsNarrow && _shape.BatchRows <= 1)
        {
            throw _room.TooMuch();
        }

        // The batches keep to the multiples of their rows, which the first row not delivered is one of.
        _shape = new ParquetReadShape(_shape.IsNarrow ? _shape.BatchRows / 2 : _shape.BatchRows, Math.Max(1, _shape.WindowBytes / 2), IsNarrow: true);
        _room.Smaller();
    }

    private ValueTask EndAsync()
    {
        ParquetBatches? batches = _batches;
        _batches = null;
        return batches?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}

/// <summary>How a Parquet scan reads: as much at once as it gains from, or as little as the memory asks.</summary>
/// <param name="BatchRows">The rows of a batch.</param>
/// <param name="WindowBytes">The bytes past which a window's batches stop doubling (<see cref="ChunkReads.Windows"/>).</param>
/// <param name="IsNarrow">Whether it keeps to one lane, reads no row group ahead of the one it decodes, and reads every group by windows.</param>
internal readonly record struct ParquetReadShape(int BatchRows, long WindowBytes, bool IsNarrow);
