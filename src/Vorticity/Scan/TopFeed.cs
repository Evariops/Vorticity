using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Expressions;

namespace Vorticity;

/// <summary>
/// The one top of a question, which every read of it fills side by side: the pieces of a file, the objects of a dataset, the
/// members of a union, each member its rows at their places in the whole (<see cref="At"/>). What any of them found sets the
/// edge of them all, which a read about to start takes into its filter (<see cref="Bounded"/>).
/// </summary>
/// <remarks>
/// A union gave each member a top of its own: a member whose rows were all past the others' read them whole to find its best,
/// and the best of each were then read again to choose among them.
/// </remarks>
internal sealed class TopFeed
{
    private readonly Held _held;
    private readonly long _first;

    /// <param name="top">The top, its owner's to dispose once every read is done.</param>
    /// <param name="path">The column of its order.</param>
    /// <param name="descending">Whether the largest comes first.</param>
    internal TopFeed(TopKeep top, string path, bool descending)
        : this(new Held(top, path, descending), first: 0)
    {
    }

    private TopFeed(Held held, long first)
    {
        _held = held;
        _first = first;
    }

    /// <summary>The column of the order.</summary>
    internal string Path => _held.Path;

    /// <summary>Whether the largest comes first.</summary>
    internal bool Descending => _held.Descending;

    /// <summary>The rows the top keeps.</summary>
    internal int Keep => _held.Top.Keep;

    /// <summary>
    /// The value past which a row enters the top no more, as last set by any read (<see cref="TopKeep.Edge"/>); null before
    /// the top holds its rows. Read without waiting for a read that adds its rows.
    /// </summary>
    internal FilterLiteral? Edge => Volatile.Read(ref _held.Edge)?.Value;

    /// <summary>The same top for a source whose first row lies at <paramref name="first"/> of this one's.</summary>
    internal TopFeed At(long first) => first == 0 ? this : new TopFeed(_held, _first + first);

    /// <summary>Adds the rows a batch keeps, whose column of the order is <paramref name="node"/>, one read at a time.</summary>
    internal async ValueTask AddAsync(RecordBatch batch, int node, CancellationToken cancellationToken)
    {
        if (batch.SelectedRows == 0)
        {
            return;
        }

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _held.Top.AddAsync(batch, node, _first + batch.StartRow, cancellationToken).ConfigureAwait(false);
            Publish();
        }
        finally
        {
            _held.Gate.Release();
        }
    }

    /// <summary>The top is this read's until it releases the gate: a read that holds it waits for no other.</summary>
    private ValueTask EnterAsync(CancellationToken cancellationToken) =>
        Execution.HeldLane.AwaitAsync(new ValueTask(_held.Gate.WaitAsync(cancellationToken)));

    /// <summary>Sets the edge as soon as the top holds the rows it keeps, rather than once it gathered as many again: for the reads about to start.</summary>
    internal async ValueTask SettleAsync(CancellationToken cancellationToken)
    {
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _held.Top.SettleAsync(cancellationToken).ConfigureAwait(false);
            Publish();
        }
        finally
        {
            _held.Gate.Release();
        }
    }

    /// <summary><paramref name="filter"/> with the rows past the edge left out (<see cref="TopRows.Bounded"/>).</summary>
    internal VortexExpr? Bounded(VortexExpr? filter) => TopRows.Bounded(filter, Path, Edge, Descending);

    /// <summary>Tells the edge to the reads that do not hold the gate, once it moved.</summary>
    private void Publish()
    {
        if (_held.Edges != _held.Top.Edges)
        {
            _held.Edges = _held.Top.Edges;
            Volatile.Write(ref _held.Edge, _held.Top.Edge is { } edge ? new Literal(edge) : null);
        }
    }

    /// <summary>What the feeds of one top share.</summary>
    private sealed class Held(TopKeep top, string path, bool descending)
    {
        internal readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        internal readonly TopKeep Top = top;
        internal readonly string Path = path;
        internal readonly bool Descending = descending;
        internal Literal? Edge;
        internal int Edges;
    }

    private sealed class Literal(FilterLiteral value)
    {
        internal readonly FilterLiteral Value = value;
    }
}
