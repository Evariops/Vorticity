using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>
/// The rows of the groups of one table, complete, a batch after the other: the groups its operators keep, in their order.
/// </summary>
/// <remarks>
/// The table stays in memory while a batch is built out of it, and may go while its reader is elsewhere: what it had not given
/// yet goes to pages, in order, and comes back a chunk at a time, each complete and read as the table was.
/// </remarks>
internal sealed class TableRows : IAsyncDisposable
{
    private readonly AggregationPartition _table;
    private readonly PartLane _lane;
    private AggregationOutcome? _outcome;

    // The groups to give, in order, which are the outcome's, and up to where they were.
    private Block<int> _groups;
    private int _count;
    private int _given;

    // The groups the table laid out before they were given, once it did.
    private Packets? _aside;

    /// <summary>The rows of <paramref name="table"/>, which goes with them, built by <paramref name="lane"/>.</summary>
    internal TableRows(AggregationPartition table, PartLane lane)
    {
        _table = table;
        _lane = lane;
    }

    /// <summary>The next batch, which its reader gives back to its lane; null past the last.</summary>
    internal async ValueTask<PartSlate?> NextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_outcome is null)
            {
                if (_aside is not null ? !await _table.NextChunkAsync(_aside, cancellationToken).ConfigureAwait(false) : _given < 0)
                {
                    return null;
                }

                await ChooseAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (_given == _count)
            {
                // A table is read once; pages may hold more.
                LetSelectionGo();
                _given = -1;
                continue;
            }

            if (!await PinAsync(cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                PartSlate slate = await _lane.BuildAsync(_outcome, _groups, _given, _count, cancellationToken).ConfigureAwait(false);
                _given += slate.Rows;
                return slate;
            }
            finally
            {
                _table.Unpin(_groups, _given, _count);
            }
        }
    }

    /// <summary>Lets the table go, and what is left of it in pages.</summary>
    public ValueTask DisposeAsync()
    {
        LetSelectionGo();
        _aside?.LetGo(0);
        _table.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>The operators choose among the groups in memory, and order them; those that come back from pages were chosen already.</summary>
    private async ValueTask ChooseAsync(CancellationToken cancellationToken)
    {
        // Nothing of it is laid out yet: a table that was is not read, its packets are.
        await _table.PinAsync(cancellationToken).ConfigureAwait(false);
        AggregationOutcome outcome = _table.Outcome();
        try
        {
            (_groups, _given, _count) = await _lane.ChooseAsync(outcome, _aside is not null, cancellationToken).ConfigureAwait(false);
            _outcome = outcome;
        }
        finally
        {
            if (_outcome is null)
            {
                outcome.LetGo();
            }

            _table.Unpin(_groups, _given, _count);
        }
    }

    /// <summary>The table stays from here on; false when it went meanwhile, its groups to come back a chunk at a time.</summary>
    private async ValueTask<bool> PinAsync(CancellationToken cancellationToken)
    {
        await _table.PinAsync(cancellationToken).ConfigureAwait(false);
        if (_table.TakeAside() is not { } aside)
        {
            return true;
        }

        _table.Unpin(default, 0, 0);
        _aside = aside;
        LetSelectionGo();
        return false;
    }

    private void LetSelectionGo()
    {
        _outcome?.LetGo();
        _outcome = null;
        _groups = default;
        _count = 0;
        _given = 0;
    }
}
