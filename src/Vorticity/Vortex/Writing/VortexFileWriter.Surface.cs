using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Execution;
using Vorticity.Layouts;
using Vorticity.Writing;

namespace Vorticity;

public sealed partial class VortexFileWriter
{
    /// <summary>The bytes a streamed write lets the sink hold before it flushes on its own.</summary>
    private const long StreamingFlushBytes = 8L << 20;

    private VortexSchema? _publicSchema;

    /// <summary>The rows of the writer's builder: those accepted and not yet sealed, then those being appended.</summary>
    private StructStore? _root;
    private ColumnsBuilder? _builder;
    private ColumnsBuilder? _typedBuilder;

    /// <summary>Where the builder's rows are laid out as a batch, over the builder's own buffers.</summary>
    private CanonicalArena? _builderArena;

    /// <summary>Where a pass-through lays out what it reshapes: a record's columns in the file's order, a selection.</summary>
    private CanonicalArena? _scratch;
    private long _acceptedRows;

    /// <summary>The rows of an appended file's rewritten tail, until the first write, flush or completion counts them.</summary>
    private long _carriedRows;
    private Type? _membersOf;
    private int[]? _members;

    /// <summary>The file's columns.</summary>
    public VortexSchema Schema => _publicSchema ??= VortexTypes.SchemaOf(_schema);

    /// <summary>
    /// The rows the file holds with those accepted so far; right after an append opens, before any
    /// write, the row the append resumes from.
    /// </summary>
    /// <remarks>
    /// An append whose file did not end on a block writes its last chunk again. The rows of that
    /// chunk are the file's already and the caller does not write them: this count starts where
    /// they start, and takes them in at the first write, flush or completion, from which on it is
    /// the file's row count.
    /// </remarks>
    public long RowCount => _acceptedRows;

    /// <summary>Rows per block, <see cref="VortexWriteOptions.BlockRows"/>, or the file's own for an append.</summary>
    public int BlockRows => _blockRows;

    /// <summary>
    /// The rows after which the chunks of every column that gathers end together, or 0 (<see cref="VortexWriteOptions.GatheredGroupRows"/>):
    /// a write that ends past a group ends them there, so a caller that holds many rows writes them a group at most at a time.
    /// </summary>
    internal long GroupRows => _groupRows;

    /// <summary>The bytes the file's indexes spilled to disk as it was written, past what their scratch's memory held.</summary>
    internal long ScratchBytes => _indexes?.ScratchBytes ?? 0;

    /// <summary>
    /// Bytes accepted and not yet handed to the sink by a flush: encoded chunks the sink holds, and
    /// rows waiting for their chunk.
    /// </summary>
    public long UnflushedBytes =>
        _sink switch
        {
            PipeSegmentSink pipe => pipe.UnflushedBytes,
            Sealing.SealingSegmentSink sealing => sealing.UnflushedBytes,
            _ => 0,
        }
        + _pendingBytes + (_root?.CommittedBytes ?? 0);

    /// <summary>Keeps the schema instance the writer was created with.</summary>
    internal void Declare(VortexSchema schema) => _publicSchema = schema;

    /// <summary>The writer's builder, over buffers from the library's pool counted for the writer; reusable, and cleared by each write.</summary>
    /// <returns>The builder; every call returns the same one.</returns>
    /// <exception cref="ObjectDisposedException">The file is completed or abandoned.</exception>
    /// <exception cref="InvalidOperationException">A write before failed and gave the file up.</exception>
    public ColumnsBuilder Builder()
    {
        ThrowIfDone();
        return _builder ??= new ColumnsBuilder(Root(), Schema, null, this);
    }

    /// <summary>The writer's builder, seen as the columns of <typeparamref name="TRecord"/>.</summary>
    /// <typeparam name="TRecord">A record whose members name columns of the file.</typeparam>
    /// <returns>The builder, sharing its rows with <see cref="Builder()"/>.</returns>
    /// <exception cref="VortexSchemaException">A member has no column.</exception>
    public ColumnsBuilder<TRecord> Builder<TRecord>()
        where TRecord : IVortexRecord<TRecord>
    {
        ThrowIfDone();
        if (_typedBuilder is ColumnsBuilder<TRecord> typed)
        {
            return typed;
        }

        StructStore root = Root();
        typed = new ColumnsBuilder<TRecord>(root, WriteBinding.Map(typeof(TRecord), TRecord.Schema, root.Type.FieldArray), this);
        _typedBuilder = typed;
        return typed;
    }

    /// <summary>Takes the rows of the writer's builder and clears it; whole blocks are sealed and encoded here once they fill a chunk.</summary>
    /// <param name="builder">The builder this writer handed out.</param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <returns>A task that completes when the rows are taken; the sink sees them at the next flush.</returns>
    /// <exception cref="ArgumentException">The builder belongs to another writer, or is a nested struct's.</exception>
    /// <exception cref="VortexSchemaException">The builder's columns hold different row counts, or a list is left open.</exception>
    public ValueTask WriteAsync(ColumnsBuilder builder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ThrowIfDone();
        if (!ReferenceEquals(builder.Owner, this))
        {
            throw new ArgumentException(
                "A builder is written by the writer that handed it out; this one is another writer's, or a nested struct's.", nameof(builder));
        }

        // A cancelled call takes nothing: the rows stay in the builder, not in the file.
        cancellationToken.ThrowIfCancellationRequested();
        return AcceptAsync(cancellationToken);
    }

    /// <summary>Appends <paramref name="rows"/> through the writer's builder, one column at a time, and takes them.</summary>
    /// <typeparam name="TRecord">The record type.</typeparam>
    /// <param name="rows">The rows, read before this returns.</param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <returns>A task that completes when the rows are taken.</returns>
    /// <remarks>Rows appended to the builder and not yet written are written with these.</remarks>
    public ValueTask WriteAsync<TRecord>(ReadOnlySpan<TRecord> rows, CancellationToken cancellationToken = default)
        where TRecord : IVortexRecord<TRecord>
    {
        ThrowIfDone();
        cancellationToken.ThrowIfCancellationRequested();
        RecordRows.Append(Builder<TRecord>(), rows);
        return AcceptAsync(cancellationToken);
    }

    /// <summary>The rows a stream gathers before it appends them to the builder, a column at a time.</summary>
    private const int StreamedRows = 256;

    /// <summary>Writes a stream of rows, grouped by <see cref="BlockRows"/>, flushing as the sink fills.</summary>
    /// <typeparam name="TRecord">The record type.</typeparam>
    /// <param name="rows">The rows.</param>
    /// <param name="cancellationToken">Cancels the enumeration and the writes.</param>
    /// <returns>A task that completes when every row is taken.</returns>
    public async ValueTask WriteAsync<TRecord>(IAsyncEnumerable<TRecord> rows, CancellationToken cancellationToken = default)
        where TRecord : IVortexRecord<TRecord>
    {
        ArgumentNullException.ThrowIfNull(rows);
        ThrowIfDone();
        int block = _blockRows > 0 ? _blockRows : VortexWriteOptions.Default.BlockRows;
        ColumnsBuilder<TRecord> builder = Builder<TRecord>();

        // The rows go to the builder a few hundred at a time and are taken a block at a time, as a
        // block's worth of rows written at once would be. The stream's own staging array is small: a
        // record may hold references, which no block of bytes can.
        TRecord[] staged = new TRecord[Math.Min(block, StreamedRows)];
        long flushAt = Math.Max(StreamingFlushBytes, 4L * _blockBytes);
        int count = 0;
        int appended = 0;
        int start = builder.Store.Rows;
        try
        {
            await foreach (TRecord row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                staged[count++] = row;
                if (count < staged.Length && appended + count < block)
                {
                    continue;
                }

                RecordRows.Append(builder, staged.AsSpan(0, count));
                appended += count;
                count = 0;
                if (appended < block)
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                appended = 0;
                await AcceptAsync(cancellationToken).ConfigureAwait(false);
                start = builder.Store.Rows;
                if (UnflushedBytes >= flushAt)
                {
                    await FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            if (count > 0)
            {
                RecordRows.Append(builder, staged.AsSpan(0, count));
                appended += count;
            }

            if (appended > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                appended = 0;
                await AcceptAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            // The rows of a block not taken leave the builder, as a block never written would have.
            if (appended > 0)
            {
                builder.Store.Truncate(start);
            }

            throw;
        }
    }

    /// <summary>Writes a batch of a scan typed by <typeparamref name="TRecord"/>: the columns decode once and encode once.</summary>
    /// <typeparam name="TRecord">The record the scan is typed by; its members cover every column of the file.</typeparam>
    /// <param name="columns">The batch, borrowed until the returned task completes.</param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <returns>A task that completes when the rows are taken.</returns>
    /// <exception cref="VortexSchemaException">A column of the file has no member, or a member's column is not of the file's type.</exception>
    public ValueTask WriteAsync<TRecord>(Columns<TRecord> columns, CancellationToken cancellationToken = default)
        where TRecord : IVortexRecord<TRecord>
    {
        ThrowIfDone();
        cancellationToken.ThrowIfCancellationRequested();
        if (!_isTabular)
        {
            throw new VortexSchemaException("A record's columns are written to a file whose root is a struct.");
        }

        int[] members = MembersOf<TRecord>();
        CanonicalArena scratch = Scratch();
        try
        {
            return PassAsync(scratch, BatchIntake.Columns(scratch, columns, members, _schema), cancellationToken);
        }
        catch
        {
            scratch.Reset();
            throw;
        }
    }

    /// <summary>
    /// Writes every batch of a scan as it comes, a batch at a time: a file's, which copies its rows,
    /// or a query's result, <c>As&lt;TRecord&gt;()</c>, which writes a rollup without building a record.
    /// </summary>
    /// <typeparam name="TRecord">The record the scan is typed by; its members cover every column of the file.</typeparam>
    /// <param name="scan">The scan, whose one sink this is.</param>
    /// <param name="cancellationToken">Cancels the scan and the writes.</param>
    /// <returns>A task that completes when every row is taken.</returns>
    /// <exception cref="VortexSchemaException">A column of the file has no member, or a member's column is not of the file's type.</exception>
    public async ValueTask WriteAsync<TRecord>(Scan<TRecord> scan, CancellationToken cancellationToken = default)
        where TRecord : IVortexRecord<TRecord>
    {
        ArgumentNullException.ThrowIfNull(scan);
        ThrowIfDone();
        LentBatches? lent = KeepsBatches();
        Scan<TRecord>.AsyncEnumerator batches = scan.Enumerate(lent?.Handover, cancellationToken);
        await using (batches.ConfigureAwait(false))
        {
            try
            {
                while (await batches.MoveNextAsync().ConfigureAwait(false))
                {
                    lent?.Take(batches.Batch);
                    try
                    {
                        await WriteAsync(batches.Current, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        lent?.Written();
                    }
                }
            }
            finally
            {
                if (lent is not null)
                {
                    await Calls.RunAsync(static ending => ending.EndAsync(), lent, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>Writes every batch of a tool scan as it comes, a batch at a time.</summary>
    /// <param name="scan">The scan, whose one sink this is; its columns are the file's.</param>
    /// <param name="cancellationToken">Cancels the scan and the writes.</param>
    /// <returns>A task that completes when every row is taken.</returns>
    /// <exception cref="VortexSchemaException">The scan's columns are not of the file's types.</exception>
    public async ValueTask WriteAsync(Scan scan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scan);
        ThrowIfDone();
        LentBatches? lent = KeepsBatches();
        Scan.AsyncEnumerator batches = scan.Enumerate(lent?.Handover, cancellationToken);
        await using (batches.ConfigureAwait(false))
        {
            try
            {
                while (await batches.MoveNextAsync().ConfigureAwait(false))
                {
                    lent?.Take(batches.Batch);
                    try
                    {
                        await WriteAsync(batches.Current, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        lent?.Written();
                    }
                }
            }
            finally
            {
                if (lent is not null)
                {
                    await Calls.RunAsync(static ending => ending.EndAsync(), lent, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>Writes a batch of a tool scan: the columns decode once and encode once.</summary>
    /// <param name="batch">The batch, borrowed until the returned task completes; its columns are the file's.</param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <returns>A task that completes when the rows are taken.</returns>
    /// <exception cref="VortexSchemaException">The batch's columns are not of the file's types.</exception>
    public ValueTask WriteAsync(BatchView batch, CancellationToken cancellationToken = default)
    {
        ThrowIfDone();
        cancellationToken.ThrowIfCancellationRequested();
        BatchIntake.RequireFits(batch.Arena.GetNode(batch.Node).DType, _schema, "The batch");
        return batch.SelectionWords.IsEmpty
            ? PassThroughAsync(batch.Arena, batch.Node, cancellationToken)
            : PassSelectedAsync(batch.Arena, batch.Node, batch.SelectionWords, cancellationToken);
    }

    /// <summary>Writes an owned batch: the columns decode once and encode once.</summary>
    /// <param name="batch">The batch; the caller still owns and disposes it.</param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <returns>A task that completes when the rows are taken.</returns>
    /// <exception cref="VortexSchemaException">The batch's columns are not of the file's types.</exception>
    public ValueTask WriteAsync(RecordBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ThrowIfDone();
        cancellationToken.ThrowIfCancellationRequested();
        BatchIntake.RequireFits(batch.DType, _schema, "The batch");
        return batch.SelectionWords.IsEmpty
            ? PassThroughAsync(batch.Arena, batch.RootIndex, cancellationToken)
            : PassSelectedAsync(batch.Arena, batch.RootIndex, batch.SelectionWords, cancellationToken);
    }

    /// <summary>Takes an engine batch whose schema the caller vouches for: the dataset's objects, the tests.</summary>
    internal ValueTask WriteBatchAsync(RecordBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ThrowIfDone();
        return PassThroughAsync(batch.Arena, batch.RootIndex, cancellationToken);
    }

    /// <summary>Seals every whole block accepted so far into a chunk and hands the encoded bytes to the sink.</summary>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <returns>A task that completes when the sink has accepted the bytes.</returns>
    /// <remarks>
    /// The only call that does I/O before <see cref="CompleteAsync"/> while the session's jobs' memory has room
    /// (<see cref="VortexSessionOptions.JobMemoryBudget"/>): short of it, a writer over a path writes its chunks to its file by
    /// itself. A partial block stays pending.
    /// </remarks>
    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDone();
        return Calls.RunAsync(
            static call => call.Writer.FlushStepAsync(call.Cancellation), (Writer: this, Cancellation: cancellationToken), cancellationToken);
    }

    private async ValueTask FlushStepAsync(CancellationToken cancellationToken)
    {
        Carry();
        if (_root is { Committed: > 0 } root)
        {
            if (_rowBlock == 0)
            {
                await HandOffAsync(root.Committed, seal: false, cancellationToken).ConfigureAwait(false);
            }
            else if (root.Committed >= _rowBlock)
            {
                await HandOffAsync(root.Committed / _rowBlock * _rowBlock, seal: !_blocksExactly, cancellationToken).ConfigureAwait(false);
            }
        }

        await SealAsync(cancellationToken).ConfigureAwait(false);

        // A flush ends the group of rows: the next one is counted from here.
        _groupTaken = 0;
        await EmitGatheredAsync(cancellationToken).ConfigureAwait(false);
        await FlushSinkAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Flushes the sink and adds the bytes it took since the last flush to the write meter.</summary>
    private async ValueTask FlushSinkAsync(CancellationToken cancellationToken)
    {
        await Execution.HeldLane.AwaitAsync(_sink.FlushAsync(cancellationToken)).ConfigureAwait(false);
        long position = _sink.Position;
        VortexTelemetry.Written(position - _meteredBytes);
        _meteredBytes = position;
    }

    /// <summary>
    /// Writes the pending rows as the tail, then the statistics, zone maps, indexes and footer, and
    /// hands everything to the sink. Rows still in the writer's builder are taken first, as a last
    /// <see cref="WriteAsync(ColumnsBuilder, CancellationToken)"/> would.
    /// </summary>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <returns>What was written: bytes by kind, each column's encodings, and every index asked for, built or abandoned with its reason.</returns>
    /// <exception cref="VortexException">An index the policy marked required was not built; the file is not completed.</exception>
    /// <exception cref="VortexSchemaException">The builder's columns hold different row counts, or a list is left open.</exception>
    /// <exception cref="ObjectDisposedException">The file is already completed or abandoned.</exception>
    /// <exception cref="InvalidOperationException">A write before failed and gave the file up.</exception>
    public async ValueTask<WriteReport> CompleteAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDone();
        await Calls.RunAsync(
            static call => call.Writer.CompleteStepAsync(call.Cancellation), (Writer: this, Cancellation: cancellationToken), cancellationToken).ConfigureAwait(false);
        return BuildReport();
    }

    private async ValueTask CompleteStepAsync(CancellationToken cancellationToken)
    {
        // The parts settled since the last was taken, those after a part given up among them, written here, awaited, before
        // the queue is asked whether one is pending: a part given up once drained them in a task nobody awaited.
        if (_partTurn is not null)
        {
            await TakePartAsync(cancellationToken).ConfigureAwait(false);
        }

        RequireNoPartPending();
        Carry();
        if (_root is { } builder && builder.Rows > builder.Committed)
        {
            await AcceptAsync(cancellationToken).ConfigureAwait(false);
        }

        _completed = true;
        if (_root is { Committed: > 0 } whole && _rowBlock > 0 && whole.Committed >= _rowBlock)
        {
            await HandOffAsync(whole.Committed / _rowBlock * _rowBlock, seal: !_blocksExactly, cancellationToken).ConfigureAwait(false);
        }

        CanonicalArena? tail = null;
        int tailRoot = -1;
        if (_root is { Committed: > 0 } rest)
        {
            tail = BuilderArena();
            tailRoot = rest.BuildRoot(tail, rest.Committed);
        }

        try
        {
            await CompleteCoreAsync(tail, tailRoot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            tail?.Reset();
        }

        _finished = true;
        VortexTelemetry.WriteEnded(_activity, _acceptedRows, _sink.Position, completed: true);
        _activity = null;
        ReleaseBuilders();
        if (_filePipe is { } file)
        {
            _sinkClosed = true;
            await Execution.HeldLane.AwaitAsync(file.CompleteAsync()).ConfigureAwait(false);
        }
        else if (_callerPipe is { } pipe)
        {
            _sinkClosed = true;
            await Execution.HeldLane.AwaitAsync(pipe.CompleteAsync()).ConfigureAwait(false);
        }

        // A file written to a location is complete when the store holds it. The put's outcome is the
        // completion's: a failure is thrown here, and not again by the disposal.
        if (_upload is { } upload)
        {
            _upload = null;
            await Execution.HeldLane.AwaitAsync(new ValueTask(upload)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gives the file up: a created file is deleted, and whatever was at its path stays as it was;
    /// an appended one is truncated back to what it was.
    /// </summary>
    /// <remarks>
    /// The caller's pipe is completed with an error, so that whatever it feeds knows the bytes are
    /// not a file. Nothing is written after this; safe to call more than once, and a no-op on a
    /// completed file.
    /// </remarks>
    public void Abandon()
    {
        if (_finished || _abandoned)
        {
            return;
        }

        // Only a merge's writer sends rows through on a lane of their own, and its owner settles them before it abandons it.
        System.Diagnostics.Debug.Assert(_flight is null, "Rows in flight land (SettleAsync) before their writer is abandoned.");
        _completed = true;
        _abandoned = true;
        VortexTelemetry.WriteEnded(_activity, _acceptedRows, _sink.Position, completed: false);
        _activity = null;
        ReleaseBuilders();
        if (_filePipe is { } file)
        {
            _sinkClosed = true;
            file.Abandon();
        }
        else if (_callerPipe is { } pipe)
        {
            _sinkClosed = true;
            pipe.Complete(new OperationCanceledException("The Vortex file was abandoned; the bytes written so far are not a file."));
        }

        // The put of a file at a location stops at once, its parts in flight with it, and aborts its upload.
        _uploadAbandoned?.Cancel();
    }

    /// <summary>Releases what the writer holds; a file not completed is abandoned first.</summary>
    /// <returns>A task that completes when everything is released.</returns>
    public async ValueTask DisposeAsync()
    {
        // Rows in flight write with what the abandon releases: they land first. Then the crew's loops, which have nothing left
        // to run, stop, each awaited.
        await SettleAsync().ConfigureAwait(false);
        if (_crew is { } crew)
        {
            _crew = null;
            await crew.EndAsync().ConfigureAwait(false);
        }

        if (!_finished)
        {
            Abandon();
        }

        // The transit contexts own pooled blocks: dropped rather than reset, each block is left to
        // the collector instead of returning to the pool. Reset, they go back for the next writer,
        // their record tables with them.
        if (_transit is not null)
        {
            for (int i = 0; i < _transit.Length; i++)
            {
                if (_transit[i] is { } context)
                {
                    TransitContexts.Return(context);
                }

                _transit[i] = null;
            }
        }

        // A staging that still keeps runs where they lie in a merge's inputs reads them no more: the merge may give them back.
        if (_staging is { } staging)
        {
            Ledger?.Release(staging, ref staging.FirstRun);
            TransitContexts.Return(staging.Context);
            _staging = null;
        }

        if (_landed is { } landed)
        {
            Ledger?.Release(landed, ref landed.FirstRun);
            TransitContexts.Return(landed.Context);
            _landed = null;
        }

        // The stagings and counted rows the line's flights left, and the passes over the keys they kept, and the rows its
        // shredded columns' chains took of chunks not compressed.
        ReleaseLine();
        ReleaseChains();

        // The trees of the declared paths a file not completed still holds.
        foreach (PathCountsBuilder builder in _paths ?? [])
        {
            builder.Release();
        }

        if (_gathering is { } gathering)
        {
            foreach (Gathering? column in gathering)
            {
                if (column?.Context is { } context)
                {
                    TransitContexts.Return(context);
                    column.Context = null;
                }

                column?.ChunkRows.Release();
            }
        }

        // The index builders hold pooled hash sets and a payload arena; their results survive. The batches' counted rows hold
        // the wide columns' hashes in blocks of the pool.
        _indexes?.Dispose();
        _counted?.Dispose();
        _counted = null;
        _across?.Release();
        _across = null;
        ReleaseBuilders();

        // The blob workspace's builder and metadata writer rent from the shared pool, and the threads
        // go back to the process's.
        _blobs?.Dispose();
        _geometryBuilder?.Dispose();
        _blobs = null;
        ReleaseColumnsAcross();
        if (_fan is { } fan)
        {
            _fan = null;
            CrewPiece.Return(fan);
        }

        // What the columns kept per block, which the zone maps and the statistics have read, and
        // what the writer kept per chunk and per segment, which the layout, the footer and the
        // report have read: the arrays go back to the shared pools for the next writer.
        for (int i = 0; i < _columns.Length; i++)
        {
            _columns[i].Release();
            _columnSegments[i].Release();
            _written[i].Release();
        }

        _chunkRows.Release();
        _flatMetadata.Release();
        _rootValidity?.Release();
        ReleaseSegments();
        _segmentCount = 0;

        // A sealing stage holds the object's key and a frame of plaintext, completed or not.
        (_sink as Sealing.SealingSegmentSink)?.Release();

        if (!_sinkClosed)
        {
            _sinkClosed = true;
            if (_sink is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync().ConfigureAwait(false);
            }

            // After the sink, which holds the file with FileShare.None.
            if (_abandoned)
            {
                TruncateAppended();
            }
        }

        // The put of an abandoned file gives up once its pipe fails, an upload in parts aborted: it is
        // awaited, so that nothing of the file is left in flight, and its failure, which the abandon
        // caused, is not the caller's.
        if (_upload is { IsCompletedSuccessfully: false } upload)
        {
            _upload = null;
            if (_abandoned)
            {
                await upload.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                VortexTelemetry.Ended(upload);
            }
            else
            {
                await upload.ConfigureAwait(false);
            }
        }

        _uploadAbandoned?.Dispose();
        _uploadAbandoned = null;

        // Last: what the writer's blocks still hold goes back to its budget, and a block a caller returns later is ignored.
        if (_own is not null)
        {
            Account.Reserve!.End();
        }

        Account.Dispose();
    }

    /// <summary>Takes the rows appended to the writer's builder, and seals them once they fill a chunk.</summary>
    private ValueTask AcceptAsync(CancellationToken cancellationToken)
    {
        StructStore root = Root();
        if (root.Inconsistency() is { } why)
        {
            throw new VortexSchemaException($"The builder cannot be written: {why}. Complete every row before writing it.");
        }

        Carry();
        int rows = root.Rows - root.Committed;
        if (rows == 0)
        {
            return ValueTask.CompletedTask;
        }

        root.Commit();
        _acceptedRows += rows;
        int committed = root.Committed;
        if (_rowBlock == 0)
        {
            return HandOffOnLaneAsync(committed, seal: false, cancellationToken);
        }

        if (_automaticChunks)
        {
            // A writer that takes its rows a block at a time takes the builder's whole blocks, a chunk's worth at least, not
            // sealed: they go through its line as any caller's rows, several blocks at once.
            long chunk = ChunkRows(root);
            if (committed >= chunk)
            {
                return HandOffOnLaneAsync((int)(_blocksExactly ? committed / _rowBlock * _rowBlock : committed / chunk * chunk), seal: !_blocksExactly, cancellationToken);
            }

            // Short of memory, whole blocks go as they come: the file is the same where its chunks are cut block by block. The
            // rows past them stay where they lie: staged, they would be copied, and their block again for its chunk.
            return committed >= _rowBlock && _own?.Lacks(root.CommittedBytes) == true
                ? HandOffOnLaneAsync(committed / _rowBlock * _rowBlock, seal: !_blocksExactly, cancellationToken)
                : ValueTask.CompletedTask;
        }

        return committed >= _rowBlock && (root.CommittedBytes >= _blockBytes || _own?.Lacks(root.CommittedBytes) == true)
            ? HandOffOnLaneAsync(committed / _rowBlock * _rowBlock, seal: true, cancellationToken)
            : ValueTask.CompletedTask;
    }

    /// <summary>
    /// Hands the first <paramref name="rows"/> accepted rows of the builder to the file as batches
    /// over the builder's own buffers, then drops them from the builder.
    /// </summary>
    /// <param name="rows">The rows: whole blocks when <paramref name="seal"/> is set.</param>
    /// <param name="seal">Whether they go out now as chunks of about the target bytes, rather than wait in transit.</param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    private async ValueTask HandOffAsync(int rows, bool seal, CancellationToken cancellationToken)
    {
        StructStore root = _root!;
        long held = root.CommittedBytes;
        CanonicalArena arena = BuilderArena();
        try
        {
            int node = root.BuildRoot(arena, rows);
            long chunk = seal ? ChunkRows(root) : rows;
            for (long start = 0; start < rows; start += chunk)
            {
                int length = (int)Math.Min(chunk, rows - start);
                int window = length == rows ? node : CanonicalSlice.SliceAcross(arena, arena, node, (int)start, length);
                await WriteCoreAsync(arena, window, seal, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            arena.Reset();
        }

        root.Discard(rows);
        if (root.Rows == 0 && _own?.Lacks(held) == true)
        {
            // The builder's buffers with its rows: its next ones grow others, as long as they are.
            root.Release();
        }
    }

    /// <summary>
    /// Rows per chunk, whole blocks: when the writer sizes the chunks, what the rows' widest column
    /// and all of them hold at their present width allow; otherwise the chunk target in bytes at
    /// that width.
    /// </summary>
    private long ChunkRows(StructStore root)
    {
        if (_automaticChunks)
        {
            long widest = 0;
            foreach (ColumnStore column in root.Children)
            {
                widest = Math.Max(widest, column.CommittedBytes);
            }

            return AutomaticChunkRows(widest, root.CommittedBytes, root.Committed);
        }

        if (_blockBytes <= 0 || root.Committed == 0)
        {
            return int.MaxValue;
        }

        long perRow = Math.Max(1, root.CommittedBytes / root.Committed);
        return Math.Max(_rowBlock, _blockBytes / perRow / _rowBlock * _rowBlock);
    }

    /// <summary>Hands the builder's accepted rows to the file before rows that arrive another way.</summary>
    private ValueTask DrainAsync(CancellationToken cancellationToken) =>
        _root is { Committed: > 0 } root ? HandOffAsync(root.Committed, seal: false, cancellationToken) : ValueTask.CompletedTask;

    /// <summary>Counts an appended file's rewritten tail in <see cref="RowCount"/>, once: at the first write, flush or completion.</summary>
    private void Carry()
    {
        _acceptedRows += _carriedRows;
        _carriedRows = 0;
    }

    /// <summary>
    /// The rows a call took handed over on a lane of the session's (<see cref="Calls"/>): the ones a call only leaves in the
    /// builder cost none. The wait for a lane is not cancelled, the rows being taken already.
    /// </summary>
    private ValueTask HandOffOnLaneAsync(int rows, bool seal, CancellationToken cancellationToken) =>
        Calls.RunAsync(
            static call => call.Writer.HandOffAsync(call.Rows, call.Seal, call.Cancellation),
            (Writer: this, Rows: rows, Seal: seal, Cancellation: cancellationToken),
            CancellationToken.None);

    private ValueTask PassThroughAsync(CanonicalArena arena, int root, CancellationToken cancellationToken) =>
        Calls.RunAsync(
            static call => call.Writer.TakeBatchAsync(call.Arena, call.Root, call.Cancellation),
            (Writer: this, Arena: arena, Root: root, Cancellation: cancellationToken),
            cancellationToken);

    private async ValueTask TakeBatchAsync(CanonicalArena arena, int root, CancellationToken cancellationToken)
    {
        Carry();
        await DrainAsync(cancellationToken).ConfigureAwait(false);
        _acceptedRows += arena.GetNode(root).Length;
        await WriteCoreAsync(arena, root, seal: false, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask PassSelectedAsync(CanonicalArena arena, int root, ReadOnlySpan<ulong> selection, CancellationToken cancellationToken)
    {
        CanonicalArena scratch = Scratch();
        try
        {
            return PassAsync(scratch, BatchIntake.Selected(scratch, scratch.ReferenceFrom(arena, root), selection), cancellationToken);
        }
        catch
        {
            scratch.Reset();
            throw;
        }
    }

    /// <summary>
    /// Writes a batch laid out in the scratch arena, which is reset once the rows are taken, or, for a batch the writer
    /// keeps, once nothing reads them (<see cref="LentBatches"/>).
    /// </summary>
    private async ValueTask PassAsync(CanonicalArena scratch, int root, CancellationToken cancellationToken)
    {
        try
        {
            await PassThroughAsync(scratch, root, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (_lent is null)
            {
                scratch.Reset();
            }
        }
    }

    /// <summary>Per column of the file, the member of <typeparamref name="TRecord"/> that holds it.</summary>
    private int[] MembersOf<TRecord>()
        where TRecord : IVortexRecord<TRecord>
    {
        if (_membersOf != typeof(TRecord))
        {
            _members = BatchIntake.Members<TRecord>(Schema);
            _membersOf = typeof(TRecord);
        }

        return _members!;
    }

    private StructStore Root() =>
        _root ??= ColumnStores.Root(_schema, Account, Session.Options.Extensions);

    private CanonicalArena BuilderArena() => _builderArena ??= new CanonicalArena(64, Account);

    private CanonicalArena Scratch() => _scratch ??= new CanonicalArena(64, Account);

    /// <summary>Gives the builder's buffers back to the pool.</summary>
    private void ReleaseBuilders()
    {
        _root?.Release();
        _builderArena?.Reset();
        _scratch?.Reset();
    }

    private void ThrowIfDone()
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        if (_givenUp)
        {
            throw new InvalidOperationException(
                "A write failed or was cancelled while blocks of it were in flight, and the writer gave its file up: dispose the "
                + "writer, which abandons the file, and write it again.");
        }
    }

    /// <summary>Whether the file was completed: its footer is with the sink.</summary>
    internal bool IsFinished => _finished;

    /// <summary>Truncates an append made over another sink back to the file's length before it.</summary>
    private void TruncateAppended()
    {
        if (_appendedPath is null || _filePipe is not null)
        {
            return;
        }

        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = System.IO.File.OpenHandle(
            _appendedPath, FileMode.Open, FileAccess.Write, FileShare.None);
        Vorticity.IO.MappedFileCache.ReleaseEverywhere(handle);
        RandomAccess.SetLength(handle, _appendOrigin);
    }
}
