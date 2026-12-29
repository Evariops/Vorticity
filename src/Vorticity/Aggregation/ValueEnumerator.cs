using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;

namespace Vorticity;

/// <summary>
/// Enumerates the values of a result of one value: what <c>await foreach</c> walks over an <see cref="Aggregation{TResult}"/>
/// or a <see cref="Projection{TResult}"/>. A batch is read into values once, with an <c>await</c>, and each value is then a
/// step of an index.
/// </summary>
/// <remarks>
/// It does not implement <see cref="IAsyncEnumerator{T}"/>: <c>await foreach</c> finds its members by name, and the
/// operators of <c>System.Linq.AsyncEnumerable</c> run on <c>ToValuesAsync</c>, after the query. Up to version 0.15,
/// <c>GetAsyncEnumerator</c> returned an <see cref="IAsyncEnumerator{T}"/>: code that kept it in a variable of that type
/// keeps it in a <c>var</c>, or walks the result with <c>await foreach</c>, which compiles the same against either.
/// </remarks>
/// <typeparam name="T">The value's type.</typeparam>
public sealed class ValueEnumerator<T> : IAsyncDisposable
{
    private readonly IAsyncEnumerator<RecordBatch> _batches;
    private readonly VortexType _type;
    private readonly IVortexRecord? _record;
    private readonly VortexExtensionRegistry? _extensions;
    private readonly CancellationTokenSource? _linked;
    private T[] _values = [];
    private int _count;
    private int _index;
    private bool _ended;

    private ValueEnumerator(ResultQuery query, CancellationTokenSource? linked, CancellationToken cancellationToken)
    {
        _batches = Execution.HeldSteps<RecordBatch>.OverAsync(query.BatchesAsync(cancellationToken), query.Session.Lanes, cancellationToken);
        _type = query.Schema[0].Type;
        _record = query.RecordOf(0);
        _extensions = query.Session.Options.Extensions;
        _linked = linked;
    }

    /// <summary>The current value, valid until the next <see cref="MoveNextAsync"/>.</summary>
    /// <exception cref="InvalidOperationException">No <see cref="MoveNextAsync"/> returned true yet, or the last returned false.</exception>
    public T Current => (uint)_index < (uint)_count ? _values[_index] : throw new InvalidOperationException(
        "The enumerator holds no value: Current is read after a MoveNextAsync that returned true, and before the next.");

    /// <summary>The values of the current batch.</summary>
    internal ReadOnlySpan<T> Batch => _values.AsSpan(0, _count);

    /// <summary>Moves to the next value, reading the next batch when the current one is spent.</summary>
    /// <returns>Whether there is one: false once the values are spent, however often it is asked again.</returns>
    public ValueTask<bool> MoveNextAsync()
    {
        if (++_index < _count)
        {
            return new ValueTask<bool>(true);
        }

        return NextBatchAsync();
    }

    /// <summary>Releases the query's batches and the values read.</summary>
    /// <returns>A task that completes when the query's buffers are back.</returns>
    public async ValueTask DisposeAsync()
    {
        await _batches.DisposeAsync().ConfigureAwait(false);
        _linked?.Dispose();
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            Array.Clear(_values);
        }
    }

    /// <summary>The values of a result of one value, read by <paramref name="query"/>'s owner with the token its caller gave.</summary>
    internal static ValueEnumerator<T> Of(ResultQuery query, CancellationToken own, CancellationToken given)
    {
        CancellationTokenSource? linked = own.CanBeCanceled && given.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(own, given)
            : null;
        CancellationToken token = linked?.Token ?? (given.CanBeCanceled ? given : own);
        return new ValueEnumerator<T>(query, linked, token);
    }

    /// <summary>Reads the next batch of a row at least into values; <see cref="Current"/> is then its first.</summary>
    /// <returns>Whether there is one.</returns>
    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
    internal async ValueTask<bool> NextBatchAsync()
    {
        _index = 0;
        _count = 0;
        while (!_ended && await _batches.MoveNextAsync().ConfigureAwait(false))
        {
            if (Load())
            {
                return true;
            }
        }

        // The batches are spent: asked again, they would start the query anew, which a query run once refuses.
        _ended = true;
        return false;
    }

    /// <summary>Reads the current batch into values: false for a batch of no row, which the next is read past.</summary>
    private bool Load()
    {
        RecordBatch batch = _batches.Current;
        CanonicalArena arena = batch.Arena;
        int rows = batch.RowCount;
        if (_values.Length < rows)
        {
            _values = new T[Math.Max(rows, Math.Min(_values.Length * 2, GroupBatches.Rows))];
        }

        int column = arena.GetNode(batch.RootIndex).GetFieldIndex(0);
        ResultValues.Copy(batch, arena, column, _type, _extensions, _values, _record);
        _count = rows;
        return rows > 0;
    }
}
