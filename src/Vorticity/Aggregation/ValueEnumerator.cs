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
/// operators of <c>System.Linq.AsyncEnumerable</c> run on <c>ToValuesAsync</c>, after the query.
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

    private ValueEnumerator(ResultQuery query, CancellationTokenSource? linked, CancellationToken cancellationToken)
    {
        _batches = query.BatchesAsync(cancellationToken);
        _type = query.Schema[0].Type;
        _record = query.RecordOf(0);
        _extensions = query.Session.Options.Extensions;
        _linked = linked;
    }

    /// <summary>The current value, valid until the next <see cref="MoveNextAsync"/>.</summary>
    public T Current => _values[_index];

    /// <summary>The values of the current batch.</summary>
    internal ReadOnlySpan<T> Batch => _values.AsSpan(0, _count);

    /// <summary>Moves to the next value, reading the next batch when the current one is spent.</summary>
    /// <returns>Whether there is one.</returns>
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

    /// <summary>Reads the next batch into values; <see cref="Current"/> is then its first.</summary>
    /// <returns>Whether there is one.</returns>
    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
    internal async ValueTask<bool> NextBatchAsync() => Load(await _batches.MoveNextAsync().ConfigureAwait(false));

    private bool Load(bool more)
    {
        _index = 0;
        if (!more)
        {
            _count = 0;
            return false;
        }

        RecordBatch batch = _batches.Current;
        CanonicalArena arena = batch.Arena;
        int rows = batch.RowCount;
        if (_values.Length < rows)
        {
            _values = new T[Math.Max(rows, Math.Min(_values.Length * 2, GroupBatches.BatchRows))];
        }

        int column = arena.GetNode(batch.RootIndex).GetFieldIndex(0);
        ResultValues.Copy(batch, arena, column, _type, _extensions, _values, _record);
        _count = rows;
        return rows > 0;
    }
}
