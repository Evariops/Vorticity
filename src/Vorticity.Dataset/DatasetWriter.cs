using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Indexes;
using Vorticity.Layouts;
using Vorticity.RowEncoding;
using Vorticity.Types;
using Vorticity.Types.Variants;
using Vorticity.Writing;

namespace Vorticity.Dataset;

/// <summary>
/// The rows of a draft, taken through the calls a file's writer takes them by, and written as the dataset's objects: one a
/// partition, each sorted by the dataset's key, every time the rows held reach <see cref="DatasetOptions.AppendBufferBytes"/>
/// and once more for all of them when the draft is committed.
/// </summary>
/// <remarks>
/// <para>
/// A dataset with neither a partition nor a key writes the rows as they come into one object, as a file's writer would.
/// Otherwise each partition's rows wait in a store of their own, in memory reserved from the session's budget, and once
/// the stores pass the bytes an append holds, or the budget refuses them more, the largest partition's rows are written:
/// their keys row-encoded, their places sorted by them, rows of one key in the order they came, then the rows gathered in
/// that order a batch at a time. Each such object carries its table of contents, the sparse index of its key and the
/// geometry of its chunks, and an object dictionary for each column it costs less than a dictionary a chunk; the synopses
/// a job keeps of its columns wait for the first merge.
/// </para>
/// <para>
/// Not thread-safe. The objects it wrote before a draft is given up stay in the store, unreferenced, for vacuum.
/// </para>
/// </remarks>
public sealed class DatasetWriter
{
    // The rows of a batch the sorted rows are written in: eight granules of the default's.
    private const int WrittenRows = 65_536;

    private readonly VortexDataset _dataset;
    private readonly DatasetSchema _schema;
    private readonly IReadOnlyDictionary<string, VariantShredding>? _shredded;

    // The tree's key the rows are sorted by, the partition leading it, and the indexed prefix of the key past it, null to
    // keep their order; the partition's value alone, null for one partition.
    private readonly SortKey? _key;
    private readonly int _prefix;
    private readonly SortKey? _partition;
    private readonly bool _buffered;
    private readonly long _bufferBytes;
    private readonly int _mostPartitions;

    // The partitions the rows went to, the last one met first; the objects written; the one object of a dataset whose
    // rows keep their order, and what the sorted ones share.
    private readonly List<Part> _parts = [];
    private Part? _lastPart;
    private readonly List<WrittenObject> _written = [];
    private readonly List<byte[]> _writtenPartitions = [];
    private ObjectOutput? _direct;
    private SortedRows? _sorted;

    // The dictionaries the object being written has columns written against, given back once it ends.
    private readonly List<ObjectDictionary> _declared = [];

    // The rows of the builders, and the arenas a batch is laid out and cut in.
    private StructStore? _intake;
    private ColumnsBuilder? _builder;
    private ColumnsBuilder? _typedBuilder;
    private CanonicalArena? _arena;
    private CanonicalArena? _scratch;
    private Type? _membersOf;
    private int[]? _members;

    // The account its partitions' stores and its arenas are counted in, under the session's jobs' budget, the process's
    // without one; closed when the writer is released, and by the collector for one never completed nor abandoned. It
    // refuses nothing: short of room, the writer writes the rows it holds (HeldAsync).
    private readonly WorkAccount _account;

    private long _rows;
    private bool _done;

    internal DatasetWriter(VortexDataset dataset, DatasetSchema schema, IReadOnlyDictionary<string, VariantShredding>? shredded)
    {
        _dataset = dataset;
        _account = new WorkAccount(QueryMemoryBudget.JobsOf(dataset.Session), "dataset writer", refuses: false);
        _schema = schema;
        _shredded = shredded;
        _bufferBytes = dataset.Options.AppendBufferBytes;
        _mostPartitions = dataset.Options.MaxPartitionsPerAppend;
        if (schema.Layout is { } plan)
        {
            if (plan.Components.Count > 0)
            {
                _key = schema.Tree;
                _prefix = Math.Min(plan.Layout.Prefix, plan.Components.Count);
            }

            _partition = plan.Partition is null ? null : SortKey.Of(plan, partition: true, components: 0);
        }

        _buffered = _key is not null || _partition is not null;
    }

    /// <summary>The dataset's columns, which the rows are written in.</summary>
    public VortexSchema Schema => _schema.Columns;

    /// <summary>The rows taken so far.</summary>
    public long RowCount => _buffered ? _rows : _direct?.Writer.RowCount ?? 0;

    /// <summary>The builder over the writer's rows, reusable, and cleared by each write.</summary>
    /// <returns>The builder; every call returns the same one.</returns>
    /// <exception cref="ObjectDisposedException">The draft was committed or given up.</exception>
    public ColumnsBuilder Builder()
    {
        if (!_buffered)
        {
            return Direct().Writer.Builder();
        }

        ThrowIfDone();
        return _builder ??= new ColumnsBuilder(Intake(), Schema, null, this);
    }

    /// <summary>The builder over the writer's rows, seen as the columns of <typeparamref name="TRecord"/>.</summary>
    /// <typeparam name="TRecord">A record whose members name columns of the dataset.</typeparam>
    /// <returns>The builder, sharing its rows with <see cref="Builder()"/>.</returns>
    /// <exception cref="VortexSchemaException">A member has no column.</exception>
    public ColumnsBuilder<TRecord> Builder<TRecord>()
        where TRecord : IVortexRecord<TRecord>
    {
        if (!_buffered)
        {
            return Direct().Writer.Builder<TRecord>();
        }

        ThrowIfDone();
        if (_typedBuilder is ColumnsBuilder<TRecord> typed)
        {
            return typed;
        }

        StructStore intake = Intake();
        typed = new ColumnsBuilder<TRecord>(intake, WriteBinding.Map(typeof(TRecord), TRecord.Schema, intake.Type.FieldArray), this);
        _typedBuilder = typed;
        return typed;
    }

    /// <summary>Takes the rows of the writer's builder and clears it.</summary>
    /// <exception cref="ArgumentException">The builder belongs to another writer, or is a nested struct's.</exception>
    /// <exception cref="VortexSchemaException">The builder's columns hold different row counts, or a list is left open.</exception>
    public ValueTask WriteAsync(ColumnsBuilder builder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!_buffered)
        {
            return Direct().Writer.WriteAsync(builder, cancellationToken);
        }

        ThrowIfDone();
        if (!ReferenceEquals(builder.Owner, this))
        {
            throw new ArgumentException(
                "A builder is written by the writer that handed it out; this one is another writer's, or a nested struct's.", nameof(builder));
        }

        cancellationToken.ThrowIfCancellationRequested();
        return AcceptAsync(cancellationToken);
    }

    /// <summary>Takes <paramref name="rows"/>, read before this returns.</summary>
    /// <typeparam name="TRecord">The record type.</typeparam>
    public ValueTask WriteAsync<TRecord>(ReadOnlySpan<TRecord> rows, CancellationToken cancellationToken = default)
        where TRecord : IVortexRecord<TRecord>
    {
        if (!_buffered)
        {
            return Direct().Writer.WriteAsync(rows, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        RecordRows.Append(Builder<TRecord>(), rows);
        return AcceptAsync(cancellationToken);
    }

    /// <summary>
    /// Takes <paramref name="records"/>, already in memory: turned into columns a part of whole blocks at a time on the
    /// session's lanes when the dataset keeps its rows in the order they come, into one object, as
    /// <see cref="VortexFileWriter.WriteRecordsAsync{TRecord}"/> does; through one builder otherwise, as
    /// <see cref="WriteAsync{TRecord}(ReadOnlySpan{TRecord}, CancellationToken)"/> does, its rows then sorted and cut by
    /// partition.
    /// </summary>
    /// <typeparam name="TRecord">The record type.</typeparam>
    /// <param name="records">The records, read before this returns.</param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <returns>A task that completes when every record is taken.</returns>
    public ValueTask WriteRecordsAsync<TRecord>(ReadOnlyMemory<TRecord> records, CancellationToken cancellationToken = default)
        where TRecord : IVortexRecord<TRecord> =>
        _buffered ? WriteAsync(records.Span, cancellationToken) : Direct().Writer.WriteRecordsAsync(records, cancellationToken);

    /// <summary>Takes a stream of rows, a block of them at a time.</summary>
    /// <typeparam name="TRecord">The record type.</typeparam>
    public async ValueTask WriteAsync<TRecord>(IAsyncEnumerable<TRecord> rows, CancellationToken cancellationToken = default)
        where TRecord : IVortexRecord<TRecord>
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (!_buffered)
        {
            await Direct().Writer.WriteAsync(rows, cancellationToken).ConfigureAwait(false);
            return;
        }

        ThrowIfDone();
        int block = _dataset.Options.Write.BlockRows;
        ColumnsBuilder<TRecord> builder = Builder<TRecord>();

        // The rows go to the builder a few hundred at a time and are taken a block at a time, as a block's worth of rows
        // written at once would be, as the file writer's stream does. The stream's own staging array is small: a record
        // may hold references, which no block of bytes can.
        TRecord[] staged = new TRecord[Math.Min(block, StreamedRows)];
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

    /// <summary>The rows a stream gathers before it appends them to the builder, a column at a time.</summary>
    private const int StreamedRows = 256;

    /// <summary>Takes a batch of a scan typed by <typeparamref name="TRecord"/>, whose members cover every column.</summary>
    /// <typeparam name="TRecord">The record the scan is typed by.</typeparam>
    /// <exception cref="VortexSchemaException">A column has no member, or a member's column is not of the column's type.</exception>
    public ValueTask WriteAsync<TRecord>(Columns<TRecord> columns, CancellationToken cancellationToken = default)
        where TRecord : IVortexRecord<TRecord>
    {
        if (!_buffered)
        {
            return Direct().Writer.WriteAsync(columns, cancellationToken);
        }

        ThrowIfDone();
        cancellationToken.ThrowIfCancellationRequested();
        CanonicalArena scratch = Scratch();
        try
        {
            Take(scratch, BatchIntake.Columns(scratch, columns, MembersOf<TRecord>(), _schema.DType));
        }
        finally
        {
            scratch.ResetKeepingBlocks();
        }

        return HeldAsync(cancellationToken);
    }

    /// <summary>Takes every batch of a scan as it comes.</summary>
    /// <typeparam name="TRecord">The record the scan is typed by; its members cover every column.</typeparam>
    public async ValueTask WriteAsync<TRecord>(Scan<TRecord> scan, CancellationToken cancellationToken = default)
        where TRecord : IVortexRecord<TRecord>
    {
        ArgumentNullException.ThrowIfNull(scan);
        Scan<TRecord>.AsyncEnumerator batches = scan.GetAsyncEnumerator(cancellationToken);
        await using (batches.ConfigureAwait(false))
        {
            while (await batches.MoveNextAsync().ConfigureAwait(false))
            {
                await WriteAsync(batches.Current, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Takes every batch of a tool scan as it comes; its columns are the dataset's.</summary>
    public async ValueTask WriteAsync(Scan scan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scan);
        Scan.AsyncEnumerator batches = scan.GetAsyncEnumerator(cancellationToken);
        await using (batches.ConfigureAwait(false))
        {
            while (await batches.MoveNextAsync().ConfigureAwait(false))
            {
                await WriteAsync(batches.Current, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Takes a batch of a tool scan, borrowed until the returned task completes; its columns are the dataset's.</summary>
    /// <exception cref="VortexSchemaException">The batch's columns are not of the dataset's types.</exception>
    public ValueTask WriteAsync(BatchView batch, CancellationToken cancellationToken = default)
    {
        if (!_buffered)
        {
            return Direct().Writer.WriteAsync(batch, cancellationToken);
        }

        ThrowIfDone();
        cancellationToken.ThrowIfCancellationRequested();
        BatchIntake.RequireFits(batch.Arena.GetNode(batch.Node).DType, _schema.DType, "The batch");
        TakeBorrowed(batch.Arena, batch.Node, batch.SelectionWords);
        return HeldAsync(cancellationToken);
    }

    /// <summary>Takes an owned batch, which the caller still disposes.</summary>
    /// <exception cref="VortexSchemaException">The batch's columns are not of the dataset's types.</exception>
    public ValueTask WriteAsync(RecordBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        BatchIntake.RequireFits(batch.DType, _schema.DType, "The batch");
        return WriteBatchAsync(batch, cancellationToken);
    }

    /// <summary>Takes an engine batch whose schema the caller vouches for: the dataset's own appends and rewrites.</summary>
    internal ValueTask WriteBatchAsync(RecordBatch batch, CancellationToken cancellationToken)
    {
        if (!_buffered)
        {
            return Direct().Writer.WriteBatchAsync(batch, cancellationToken);
        }

        ThrowIfDone();
        cancellationToken.ThrowIfCancellationRequested();
        TakeBorrowed(batch.Arena, batch.RootIndex, batch.SelectionWords);
        return HeldAsync(cancellationToken);
    }

    /// <summary>
    /// Writes what the partitions hold and returns every object written, for the commit that takes them; the writer takes
    /// no row after. A dataset without a key places the objects' rows from <paramref name="firstRow"/> on, in the order
    /// they were written.
    /// </summary>
    internal async ValueTask<List<WrittenObject>> FinishAsync(long firstRow, CancellationToken cancellationToken)
    {
        ThrowIfDone();
        try
        {
            if (_direct is { } direct)
            {
                _direct = null;
                if (await _dataset.CompleteAsync(direct, firstRow, cancellationToken).ConfigureAwait(false) is { } written)
                {
                    _written.Add(written);
                }
            }

            if (_intake is { } intake && intake.Rows > intake.Committed)
            {
                await AcceptAsync(cancellationToken).ConfigureAwait(false);
            }

            await WritePartsAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _done = true;
            Release();
        }

        // The objects of a dataset without a key, placed as they were written, which their keys in the tree say.
        if (_buffered && _key is null)
        {
            long at = firstRow;
            for (int i = 0; i < _written.Count; i++)
            {
                _written[i] = VortexDataset.Placed(_written[i], _writtenPartitions[i], at);
                at += _written[i].Entry.Rows;
            }
        }

        return _written;
    }

    /// <summary>
    /// Writes what each partition holds, in their order, each object put while the next is written: one put after the other,
    /// an append of 24 partitions waited for the store 24 times. The puts not done when one fails are called off.
    /// </summary>
    private async ValueTask WritePartsAsync(CancellationToken cancellationToken)
    {
        int most = Math.Min(PutsAhead, _dataset.Session.Options.MaxConcurrentReads);
        Ahead<(byte[] Partition, long Bytes), WrittenObject?> puts =
            new Ahead<(byte[] Partition, long Bytes), WrittenObject?>(most, "dataset.puts_ahead", cancellationToken);
        await using (puts.ConfigureAwait(false))
        {
            long ahead = 0;
            foreach (Part part in _parts)
            {
                if (await WriteObjectAsync(part, puts.Token).ConfigureAwait(false) is not { } output)
                {
                    continue;
                }

                // One put at least is ahead, whatever its bytes: what the others hold is bounded.
                long bytes = output.Pending.IsStreamed ? ObjectSegmentSink.DefaultStreamedFromBytes : output.Pending.HeldBytes;
                try
                {
                    while (puts.Count > 0 && (!puts.HasRoom || ahead + bytes > PutAheadBytes))
                    {
                        await TakeAsync().ConfigureAwait(false);
                    }
                }
                catch
                {
                    // A put before it failed: this one is not begun, and its bytes go back.
                    await output.Pending.DiscardAsync().ConfigureAwait(false);
                    throw;
                }

                puts.Begin((part.Partition, bytes), _dataset.SealAsync(output, output.Writer.RowCount, 0, puts.Token));
                ahead += bytes;
            }

            while (puts.Count > 0)
            {
                await TakeAsync().ConfigureAwait(false);
            }

            // Awaits the oldest put, whose object is written then, at its partition's place.
            async ValueTask TakeAsync()
            {
                ((byte[] partition, long bytes), WrittenObject? written) = await puts.NextAsync().ConfigureAwait(false);
                ahead -= bytes;
                Wrote(written, partition);
            }
        }
    }

    /// <summary>The objects of an append put at once at most.</summary>
    private const int PutsAhead = 32;

    /// <summary>The bytes the objects put at once hold at most, but for the first.</summary>
    private const long PutAheadBytes = 64L << 20;

    /// <summary>Gives the rows up: what the partitions hold is dropped, and the objects written stay for vacuum.</summary>
    internal async ValueTask AbandonAsync()
    {
        _done = true;
        if (_direct is { } direct)
        {
            _direct = null;
            await direct.DisposeAsync().ConfigureAwait(false);
        }

        Release();
    }

    /// <summary>The one object of a dataset whose rows keep their order, started at the first row.</summary>
    private ObjectOutput Direct()
    {
        ThrowIfDone();
        return _direct ??= _dataset.StartObjectUnder(_schema, shredded: _shredded, countsPaths: _dataset.Options.PathDirectoryOnAppend);
    }

    /// <summary>The store the builders fill: the one partition's own when the dataset has no partition.</summary>
    private StructStore Intake()
    {
        if (_intake is not null)
        {
            return _intake;
        }

        _intake = NewStore();
        if (_partition is null)
        {
            _parts.Add(_lastPart = new Part([], _intake));
        }

        return _intake;
    }

    /// <summary>Takes the rows the builders hold: each partition's copied to its store, unless the store is theirs.</summary>
    private ValueTask AcceptAsync(CancellationToken cancellationToken)
    {
        StructStore intake = Intake();
        if (intake.Inconsistency() is { } why)
        {
            throw new VortexSchemaException($"The builder cannot be written: {why}. Complete every row before writing it.");
        }

        int rows = intake.Rows - intake.Committed;
        if (rows == 0)
        {
            return ValueTask.CompletedTask;
        }

        intake.Commit();
        if (_partition is null)
        {
            _rows += rows;
        }
        else
        {
            CanonicalArena arena = Arena();
            try
            {
                Take(arena, intake.BuildRoot(arena, rows));
            }
            finally
            {
                arena.ResetKeepingBlocks();
                intake.Truncate(0);
                intake.Commit();
            }
        }

        return HeldAsync(cancellationToken);
    }

    /// <summary>
    /// Takes the rows a borrowed batch selects, every row when it selects none: referenced from the scratch arena, so that
    /// what the partition's value adds lands there and not in the caller's.
    /// </summary>
    private void TakeBorrowed(CanonicalArena arena, int root, ReadOnlySpan<ulong> selection)
    {
        CanonicalArena scratch = Scratch();
        try
        {
            int node = scratch.ReferenceFrom(arena, root);
            Take(scratch, selection.IsEmpty ? node : BatchIntake.Selected(scratch, node, selection));
        }
        finally
        {
            scratch.ResetKeepingBlocks();
        }
    }

    /// <summary>
    /// Copies the rows of <paramref name="root"/>, a struct of the dataset's columns in <paramref name="arena"/>, to their
    /// partitions' stores: whole when they share one partition, as a batch's rows mostly do, gathered by partition otherwise.
    /// </summary>
    private void Take(CanonicalArena arena, int root)
    {
        int rows = arena.GetNode(root).Length;
        if (rows == 0)
        {
            return;
        }

        if (_partition is null)
        {
            // The builders fill the one partition's store: rows they hold and were not written yet would come apart.
            StructStore only = Intake();
            if (only.Rows > only.Committed)
            {
                throw new InvalidOperationException(
                    "The writer's builder holds rows not written yet; write them before rows that come another way.");
            }

            StoreRows.Append(only, arena, root);
            only.Commit();
        }
        else
        {
            RecordBatch view = RecordBatch.Over(arena, root, 0, null);
            RowKeys partitions;
            try
            {
                partitions = _partition.Encode(view);
            }
            finally
            {
                view.Dispose();
            }

            using (partitions)
            {
                int other = 1;
                while (other < rows && partitions.Same(0, other))
                {
                    other++;
                }

                if (other == rows)
                {
                    Part part = PartOf(partitions.Row(0));
                    StoreRows.Append(part.Store, arena, root);
                    part.Store.Commit();
                }
                else
                {
                    Split(arena, root, rows, partitions);
                }
            }
        }

        _rows += rows;
    }

    /// <summary>
    /// The rows of a batch of several partitions, each partition's copied to its store in their order: run by run where they
    /// come in runs of a partition, as rows in the order of their time do, each run a view of the batch copied once; gathered
    /// by partition otherwise, a stable sort of the rows by it, each partition's rows gathered then copied.
    /// </summary>
    private void Split(CanonicalArena arena, int root, int rows, RowKeys partitions)
    {
        // A run is a partition's next rows in their order: the runs copied in turn keep each partition's rows in it. A
        // million rows of 16 hours in the order of their time sorted by the hour, then each hour's gathered and copied: a
        // fifth of the append.
        int runs = 1;
        for (int row = 1; row < rows && runs <= rows / RowsPerRun; row++)
        {
            runs += partitions.Same(row - 1, row) ? 0 : 1;
        }

        if (runs <= rows / RowsPerRun)
        {
            for (int at = 0, end; at < rows; at = end)
            {
                end = at + 1;
                while (end < rows && partitions.Same(at, end))
                {
                    end++;
                }

                Part part = PartOf(partitions.Row(at));
                StoreRows.Append(part.Store, arena, CanonicalSlice.SliceAcross(arena, arena, root, at, end - at));
                part.Store.Commit();
            }

            return;
        }

        Block<int> rented = Blocks.Rent<int>(rows);
        try
        {
            Span<int> order = rented;
            for (int i = 0; i < rows; i++)
            {
                order[i] = i;
            }

            partitions.SortStable(order);
            for (int at = 0, end; at < rows; at = end)
            {
                end = at + 1;
                while (end < rows && partitions.Same(order[at], order[end]))
                {
                    end++;
                }

                Part part = PartOf(partitions.Row(order[at]));
                StoreRows.Append(part.Store, arena, CanonicalFilter.Apply(arena, root, order.Slice(at, end - at)));
                part.Store.Commit();
            }
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    /// <summary>The rows a run of one partition holds on average at least for a batch to be copied run by run (<see cref="Split"/>).</summary>
    private const int RowsPerRun = 64;

    /// <summary>The partition of value <paramref name="partition"/>, row-encoded, met before or new.</summary>
    /// <exception cref="ArgumentException">The append would touch more partitions than the dataset allows one.</exception>
    private Part PartOf(ReadOnlySpan<byte> partition)
    {
        if (_lastPart is { } last && partition.SequenceEqual(last.Partition))
        {
            return last;
        }

        foreach (Part part in _parts)
        {
            if (partition.SequenceEqual(part.Partition))
            {
                return _lastPart = part;
            }
        }

        if (_parts.Count >= _mostPartitions)
        {
            throw new ArgumentException(
                $"The append touches more than {_mostPartitions} partitions (DatasetOptions.MaxPartitionsPerAppend), each an object at " +
                "least and merges after; nothing it wrote is committed. Split it by partition, or raise the bound for a load of history.");
        }

        Part made = new Part(partition.ToArray(), NewStore());
        _parts.Add(made);
        return _lastPart = made;
    }

    /// <summary>
    /// Writes the largest partition's rows, then the next's, while the rows held pass the bytes an append holds, or they are
    /// worth writing and the budget has no room for as much again as the writer holds: the buffers of every partition may
    /// double in one call, whose rows go to all of them.
    /// </summary>
    private async ValueTask HeldAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            long held = 0;
            Part? largest = null;
            foreach (Part part in _parts)
            {
                long bytes = part.Store.CommittedBytes;
                held += bytes;
                if (bytes > 0 && (largest is null || bytes > largest.Store.CommittedBytes))
                {
                    largest = part;
                }
            }

            bool lacks = held >= _account.Budget.WorthWriting && !_account.Budget.HasRoom(_account.Held);
            if (largest is null || (held < _bufferBytes && !lacks))
            {
                return;
            }

            await WritePartAsync(largest, cancellationToken).ConfigureAwait(false);
            if (lacks)
            {
                // Its buffers with its rows: the partition's next ones grow others, as long as they are.
                largest.Store.Release();
            }
        }
    }

    /// <summary>Writes the rows a partition holds as one object, puts it, and empties the partition's store.</summary>
    private async ValueTask WritePartAsync(Part part, CancellationToken cancellationToken)
    {
        if (await WriteObjectAsync(part, cancellationToken).ConfigureAwait(false) is { } output)
        {
            Wrote(await _dataset.SealAsync(output, output.Writer.RowCount, 0, cancellationToken).ConfigureAwait(false), part.Partition);
        }
    }

    /// <summary>Keeps <paramref name="written"/>, an object of <paramref name="partition"/> put.</summary>
    private void Wrote(WrittenObject? written, byte[] partition)
    {
        if (written is { } made)
        {
            _written.Add(made);
            _writtenPartitions.Add(partition);
        }
    }

    /// <summary>
    /// Writes the rows a partition holds as one object, sorted by the key when the dataset has one, and empties its store:
    /// the keys encoded over every row, their places sorted, then the rows gathered in that order a batch at a time, or taken
    /// as they lie when they came in it. The object is written and not put yet, its writer released; null when the partition
    /// holds no row.
    /// </summary>
    private ValueTask<ObjectOutput?> WriteObjectAsync(Part part, CancellationToken cancellationToken) =>
        Execution.HeldLane.StepAsync(_dataset.Session.Lanes, () => WriteObjectOnLaneAsync(part, cancellationToken), cancellationToken);

    private async ValueTask<ObjectOutput?> WriteObjectOnLaneAsync(Part part, CancellationToken cancellationToken)
    {
        StructStore store = part.Store;
        int rows = store.Committed;
        if (rows == 0)
        {
            return null;
        }

        CanonicalArena arena = Arena();
        RowKeys? keys = null;
        Block<int> order = default;
        ObjectOutput? output = null;
        ObjectOutput completed;
        try
        {
            int root = store.Build(arena, rows);
            if (_key is { } key)
            {
                // The keys of the whole part, their order and the sort's scratch weigh as much as the part: counted with its
                // stores, in the writer's account.
                RecordBatch all = RecordBatch.Over(arena, root, 0, null);
                try
                {
                    keys = key.Encode(all, _account);
                }
                finally
                {
                    all.Dispose();
                }

                // Rows that come in the key's order keep no order of their own: each batch is a view of the store's, where
                // it was a copy of every column gathered.
                if (!keys.IsAscending())
                {
                    order = Blocks.Rent<int>(_account, rows);
                    Span<int> places = order;
                    for (int i = 0; i < rows; i++)
                    {
                        places[i] = i;
                    }

                    keys.SortStable(places);
                }
            }

            output = _dataset.StartObjectUnder(
                _schema, inKeyOrder: keys is not null, rowBound: rows, contents: true, shredded: _shredded, countsPaths: _dataset.Options.PathDirectoryOnAppend);
            VortexFileWriter writer = output.Writer;
            DeclareDictionaries(writer, arena, root, rows);
            SortedRows? sorted = keys is null ? null : _sorted ??= new SortedRows(_key!, _prefix, skip: _partition is null ? 0 : 1);
            RecordBatch? batch = null;
            try
            {
                // A batch a group of rows at most, so that the chunks of every column end together where the writer's groups
                // do, and the object's lanes and ranges are cut there (DatasetOptions.GroupRows); a block at most without the
                // room for as many rows again, which a batch is gathered in: the chunks are the writer's to cut either way.
                int batchRows = writer.GroupRows is > 0 and < WrittenRows ? (int)writer.GroupRows : WrittenRows;
                if (writer.BlockRows > 0 && !_account.Budget.HasRoom(store.CommittedBytes))
                {
                    batchRows = Math.Min(batchRows, writer.BlockRows);
                }

                for (int start = 0; start < rows; start += batchRows)
                {
                    // The store's rows laid out again over an arena emptied for each batch, so that the gathered rows
                    // are copied a batch at a time and not twice whole.
                    int count = Math.Min(batchRows, rows - start);
                    arena.ResetKeepingBlocks();
                    root = store.Build(arena, rows);
                    int node = order.Bytes is null
                        ? (count == rows ? root : CanonicalSlice.SliceAcross(arena, arena, root, start, count))
                        : CanonicalFilter.Apply(arena, root, order.AsSpan(start, count));
                    batch = RecordBatch.Over(arena, node, 0, batch);
                    if (sorted is not null)
                    {
                        sorted.Take(new OrderedRows(keys!, order, start), 0, count, writer.BlockRows);
                    }

                    await writer.WriteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                    batch.Dispose();
                }

                sorted?.Finish(writer);
            }
            catch
            {
                sorted?.Clear();
                batch?.Dispose();
                throw;
            }

            // Keyed by its first row's key and bounded by its last's; placed in its partition once the draft is committed,
            // when the dataset has no key (FinishAsync).
            completed = output;
            output = null;
            OrderedRows ordered = new OrderedRows(keys!, order, 0);
            completed.Keys = keys is null ? null : (ordered.KeyAt(0).ToArray(), ordered.KeyAt(rows - 1).ToArray());
            completed.Partition = keys is null && _partition is not null ? part.Partition : null;
            await VortexDataset.EndWritingAsync(completed, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (output is not null)
            {
                await output.DisposeAsync().ConfigureAwait(false);
            }

            keys?.Dispose();
            Blocks.Return(_account, order);

            // The object's writer ended, or given up: it wrote what it reads of them.
            foreach (ObjectDictionary dictionary in _declared)
            {
                dictionary.LetGo();
            }

            _declared.Clear();
            arena.ResetKeepingBlocks();
        }

        store.Truncate(0);
        store.Commit();
        return completed;
    }

    /// <summary>
    /// Declares to <paramref name="writer"/> each column's object dictionary, of the values of the store's rows, where it
    /// costs less than a dictionary a chunk: the writer prices it; the key's first column, sorted, is priced as such.
    /// </summary>
    private void DeclareDictionaries(VortexFileWriter writer, CanonicalArena arena, int root, int rows)
    {
        CanonicalNode node = arena.GetNode(root);
        for (int field = 0; field < _schema.DType.FieldCount; field++)
        {
            DType type = _schema.DType.GetField(field);
            if (!ObjectDictionary.Holds(type))
            {
                continue;
            }

            int column = node.GetFieldIndex(field);
            if (ObjectDictionary.Of(arena, column) is { } dictionary)
            {
                // Its writer reads it until the object ends; one it refuses, as it does most of a column of many values, no one.
                if (writer.TryDeclareDictionary(field, dictionary, rows, RowBytes(arena, column, type, rows), sorted: field == _schema.SortedColumn))
                {
                    _declared.Add(dictionary);
                }
                else
                {
                    dictionary.LetGo();
                }
            }
        }
    }

    /// <summary>The bytes a column's values take over its rows, uncompressed: text's bytes, a number's width a row.</summary>
    private static long RowBytes(CanonicalArena arena, int column, DType type, int rows)
    {
        if (type.Kind == DTypeKind.Primitive)
        {
            return (long)rows * type.PType.ByteWidth();
        }

        CanonicalNode node = arena.GetNode(column);
        long bytes = 0;
        for (int row = 0; row < rows; row++)
        {
            bytes += LiteralReader.ViewAt(node, row).Length;
        }

        return bytes;
    }

    /// <summary>Per column of the dataset, the member of <typeparamref name="TRecord"/> that holds it.</summary>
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

    private StructStore NewStore()
    {
        VortexSessionOptions options = _dataset.Session.Options;
        return ColumnStores.Root(_schema.DType, _account, options.Extensions);
    }

    private CanonicalArena Arena() => _arena ??= new CanonicalArena(64, _account);

    private CanonicalArena Scratch() => _scratch ??= new CanonicalArena(64, _account);

    private void ThrowIfDone() => ObjectDisposedException.ThrowIf(_done, this);

    /// <summary>Gives the stores' buffers back to the pool and what they held back to the budget.</summary>
    private void Release()
    {
        foreach (Part part in _parts)
        {
            part.Store.Release();
        }

        _parts.Clear();
        _lastPart = null;
        if (!ReferenceEquals(_intake, null) && _partition is not null)
        {
            _intake.Release();
        }

        _intake = null;
        _builder = null;
        _typedBuilder = null;
        _arena?.Reset();
        _scratch?.Reset();
        _account.Dispose();
    }

    /// <summary>One partition's rows: its value, row-encoded, empty for the one partition, and the store that holds them.</summary>
    private sealed class Part(byte[] partition, StructStore store)
    {
        internal byte[] Partition { get; } = partition;

        internal StructStore Store { get; } = store;
    }
}
