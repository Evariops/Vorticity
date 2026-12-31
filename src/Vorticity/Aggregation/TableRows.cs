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
    private AggregationPartition _table;
    private readonly PartLane _lane;
    private AggregationOutcome? _outcome;

    // The groups to give, in order, which are the outcome's, and up to where they were.
    private Block<int> _groups;
    private int _count;
    private int _given;
    private bool _read;

    // The groups of the batch made ahead of its reader, not known to be taken; and those taken that lie first in the pages the
    // table went to since.
    private int _ahead;
    private int _passed;

    // The groups the table laid out before they were given, once it did.
    private Packets? _aside;

    /// <summary>The rows of <paramref name="table"/>, which goes with them, built by <paramref name="lane"/>.</summary>
    internal TableRows(AggregationPartition table, PartLane lane)
    {
        _table = table;
        _lane = lane;
    }

    /// <summary>The rows of <paramref name="table"/>, once those of the last one are over: a stream's, one table after the other.</summary>
    internal void Again(AggregationPartition table)
    {
        _table = table;
        _outcome = null;
        (_groups, _count, _given) = (default, 0, 0);
        (_ahead, _passed) = (0, 0);
        _read = false;
    }

    /// <summary>Whether the rows are those of <paramref name="table"/>.</summary>
    internal bool IsOf(AggregationPartition table) => ReferenceEquals(_table, table);

    /// <summary>
    /// The table, empty, once every row of it was given, for its stream to go on with (<see cref="AggregationPartition.TryRestart"/>);
    /// null when it is to be let go of (<see cref="DisposeAsync"/>).
    /// </summary>
    internal AggregationPartition? TakeEmptied() => _read && _aside is null && _table.TryRestart() ? _table : null;

    /// <summary>The table, once every row of it was given and none came back from pages, its caller's from now on; null otherwise.</summary>
    internal AggregationPartition? TakeRead() => _read && _aside is null ? _table : null;

    /// <summary>
    /// Whether the operators chose among the groups in memory, and ordered them; those that come back from pages were chosen
    /// already. False when that takes more than the memory has beside the table: none was given, and the table is to be cut
    /// (<see cref="CutAsync"/>).
    /// </summary>
    internal async ValueTask<bool> TryChooseAsync(CancellationToken cancellationToken)
    {
        // Some of its groups went before any was read: the rest follows them, and its packets are read instead.
        await _table.PinAsync(cancellationToken).ConfigureAwait(false);
        if (_aside is null && _table.HasAside)
        {
            _table.Unpin();
            return false;
        }

        AggregationOutcome? outcome = null;
        try
        {
            outcome = await _lane.ReadAsync(_table, cancellationToken).ConfigureAwait(false);
            (_groups, _given, _count) = await _lane.ChooseAsync(outcome, _aside is not null, cancellationToken).ConfigureAwait(false);
            int passed = Math.Min(_passed, _count - _given);
            _given += passed;
            _passed -= passed;
            _outcome = outcome;
            return true;
        }
        catch (VortexMemoryException) when (_aside is null && _table.CanLayOut && _table.GroupCount > 1)
        {
            return false;
        }
        finally
        {
            if (_outcome is null)
            {
                outcome?.LetGo();
                _table.Unpin();
            }
            else
            {
                _table.Unpin(_groups, _given, _count);
            }
        }
    }

    /// <summary>The packets of the table, laid out whole, for tables of fewer groups each to read; the rows are over.</summary>
    internal async ValueTask<Packets> CutAsync(CancellationToken cancellationToken)
    {
        await _table.EmptyAsync(cancellationToken).ConfigureAwait(false);
        return _table.TakeAside() ?? throw new InvalidOperationException("A table of groups was cut in no packet.");
    }

    /// <summary>The last batch, made ahead of its reader and let go of before that took it.</summary>
    internal async ValueTask<PartSlate> AgainAsync(CancellationToken cancellationToken)
    {
        _ahead = 0;
        return await NextAsync(cancellationToken, isAhead: true).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The groups of a batch let go of are not there any more.");
    }

    /// <summary>
    /// The next batch, which its reader gives back to its lane; null past the last. One made ahead of its reader
    /// (<paramref name="isAhead"/>) is taken for read once the next is asked for: until then it may be made again.
    /// </summary>
    internal async ValueTask<PartSlate?> NextAsync(CancellationToken cancellationToken, bool isAhead = false)
    {
        while (true)
        {
            if (_outcome is null)
            {
                if (_aside is null ? _read : !await _table.NextChunkAsync(_aside, cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }

                if (!await TryChooseAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("The groups of a table are chosen before the first of them is asked for.");
                }

                continue;
            }

            if (!await PinAsync(cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            _given += _ahead;
            _ahead = 0;

            if (_given == _count)
            {
                // A table is read once; pages may hold more.
                LetSelectionGo();
                _table.Unpin(default, 0, 0);
                _read = true;
                continue;
            }

            if (await TryBuildAsync(isAhead, cancellationToken).ConfigureAwait(false) is { } slate)
            {
                return slate;
            }

            // Nothing but the table can make the room: what is left of it goes, and comes back a chunk at a time.
            await _table.EmptyAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The next batch of the table, which is pinned, and is not any more; null when the memory has no room for one beside it.</summary>
    private async ValueTask<PartSlate?> TryBuildAsync(bool isAhead, CancellationToken cancellationToken)
    {
        try
        {
            PartSlate slate = await _lane.BuildAsync(_outcome!, _groups, _given, _count, cuts: !_table.CanLayOut, cancellationToken).ConfigureAwait(false);
            if (isAhead)
            {
                _ahead = slate.Rows;
            }
            else
            {
                _given += slate.Rows;
            }

            return slate;
        }
        catch (VortexMemoryException) when (_table.CanLayOut)
        {
            return null;
        }
        finally
        {
            _table.Unpin(_groups, _given, _count);
        }
    }

    /// <summary>Lets the table go, and what is left of it in pages.</summary>
    public ValueTask DisposeAsync()
    {
        if (_table.TryEnd())
        {
            LetSelectionGo();
        }

        _aside?.LetGo(0);
        _aside = null;
        return ValueTask.CompletedTask;
    }

    /// <summary>The table stays from here on; false when it went meanwhile, its groups to come back a chunk at a time.</summary>
    private async ValueTask<bool> PinAsync(CancellationToken cancellationToken)
    {
        await _table.PinAsync(cancellationToken).ConfigureAwait(false);
        if (_table.TakeAside() is not { } aside)
        {
            return true;
        }

        LetSelectionGo();
        _table.Unpin(default, 0, 0);
        _aside = aside;
        _passed = _ahead;
        _ahead = 0;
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
