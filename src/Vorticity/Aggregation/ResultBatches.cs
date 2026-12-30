using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Execution;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>
/// The batches of a result, one at a time: each the reader's until it comes for the next one, or ends the stream.
/// </summary>
/// <remarks>
/// Between two batches the reader owes nothing to anyone: it may come back in an hour, or never. The work it reads says so
/// (<see cref="Work.AtCaller"/>), and whoever lacks memory meanwhile takes all of it that can go to disk without waiting for
/// the reader to move.
/// </remarks>
internal abstract class ResultBatches : IAsyncEnumerator<RecordBatch>
{
    private RecordBatch? _given;
    private Work.Visit _away;

    /// <summary>The batch the last move gave.</summary>
    public RecordBatch Current => _given ?? throw new InvalidOperationException("The stream has no current batch.");

    /// <summary>The work the batches come from; null before it begins, and once it ended.</summary>
    internal abstract Work? Work { get; }

    /// <summary>The batch <see cref="BuildAsync"/> just built.</summary>
    internal abstract RecordBatch Built { get; }

    /// <summary>Builds the next batch, the one before it given back; false past the last.</summary>
    internal abstract ValueTask<bool> BuildAsync();

    /// <summary>Lets go of everything the stream holds, however far it was read, once its reader is done with it (<see cref="ReaderIsDone"/>).</summary>
    public abstract ValueTask DisposeAsync();

    /// <inheritdoc/>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    public async ValueTask<bool> MoveNextAsync()
    {
        ComeBack();
        _given = null;
        if (!await BuildAsync().ConfigureAwait(false))
        {
            return false;
        }

        _given = Built;
        _away = Work?.AtCaller() ?? default;
        return true;
    }

    /// <summary>The reader holds no batch any more: first of all as the stream is let go of.</summary>
    private protected void ReaderIsDone()
    {
        ComeBack();
        _given = null;
    }

    private void ComeBack()
    {
        _away.Dispose();
        _away = default;
    }
}
