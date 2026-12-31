using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Serialization.Schemas;
using Vorticity.Types;
using Vorticity.Types.Serialization;
using Vorticity.Writing;

namespace Vorticity;

public sealed partial class VortexFileWriter
{
    /// <summary>What an append carries; null on a plain write, which pays only this reference.</summary>
    private AppendState? _append;

    private sealed class AppendState
    {
        internal required OldColumn[] Old { get; init; }

        internal required bool Reopened { get; init; }

        internal required int Boundary { get; init; }

        internal required bool[] NoZoneMap { get; init; }

        internal ScalarStore Scalars { get; } = new ScalarStore();
    }

    /// <summary>
    /// Opens <paramref name="path"/> to continue it: the batches written next follow its rows. The
    /// old bytes stay where they are, and the new chunks, indexes and tail follow the old end of
    /// file.
    /// </summary>
    /// <param name="path">A file this writer produced, or one of the same shape.</param>
    /// <param name="options">
    /// Write-time policy; null to take the file's own. <see cref="VortexWriteOptions.RowBlockSize"/>
    /// is the file's zone length whatever is given, and the index policy is the file's directory's
    /// when <paramref name="options"/> is null. <see cref="VortexWriteOptions.KeyEncoder"/> is never
    /// stored, so a file with composite keys wants it given again.
    /// </param>
    /// <param name="cancellationToken">Cancels the reads and the first writes.</param>
    /// <returns>The writer; the caller writes, completes and disposes it.</returns>
    /// <remarks>
    /// When the file's row count is not a whole number of blocks, its last chunk is read and written
    /// again, which costs one chunk whatever the file's size. The append is not atomic:
    /// <see cref="VortexFileRepair.RepairAsync"/> truncates a torn one.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    /// <exception cref="VortexUnsupportedException">The file's layout is not one this writer can continue.</exception>
    /// <exception cref="VortexFormatException">The file is malformed.</exception>
    internal static async ValueTask<VortexFileWriter> AppendAsync(
        string path, VortexWriteOptions? options = null, CancellationToken cancellationToken = default) =>
        await AppendAsync(path, options, null, VortexSession.Default, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// The same append, over a sink <paramref name="wrap"/> builds from the opened stream and the
    /// offset the next byte lands at.
    /// </summary>
    internal static async ValueTask<VortexFileWriter> AppendAsync(
        string path,
        VortexWriteOptions? options,
        Func<Stream, long, ISegmentSink>? wrap,
        CancellationToken cancellationToken) =>
        await AppendAsync(path, options, wrap, VortexSession.Default, cancellationToken).ConfigureAwait(false);

    internal static async ValueTask<VortexFileWriter> AppendAsync(
        string path,
        VortexWriteOptions? options,
        Func<Stream, long, ISegmentSink>? wrap,
        VortexSession session,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (wrap is null && Vorticity.IO.ObjectStoreRegistry.IsLocation(path))
        {
            // An object cannot grow: appending to one would write it again whole, which the caller
            // does better knowingly, or avoids with a dataset, made for rows that keep coming.
            throw new NotSupportedException(
                $"'{path}' is a location, and an object in a store cannot be appended to: write the file again, or keep its rows in a dataset.");
        }

        AppendPlan plan;
        ImmutableDictionary<string, ReadOnlyMemory<byte>> metadata;
        Sealing.SealedLayout? sealedLayout;
        VortexFile file = await session.OpenAsync(path, null, cancellationToken).ConfigureAwait(false);
        await using (file.ConfigureAwait(false))
        {
            VortexFileRepair.ThrowIfTorn(path, file, "An append");

            // A sealed file is continued with an epoch under the data key it names; a session that
            // seals what it writes adds no plaintext to a plain one.
            sealedLayout = file.SealedLayout;
            if (sealedLayout is null && session.Seals)
            {
                throw RefusedPlainAppend(path, "an append");
            }

            plan = await AppendPlan.ReadAsync(file, options, sealedLayout is not null, cancellationToken).ConfigureAwait(false);
            try
            {
                metadata = await UserMetadata.ReadAsync(file, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                plan.Release();
                throw;
            }
        }

        // What the plan holds goes back once the writer is made and has written the reopened rows, or failed to.
        try
        {
            return await OpenAppendWriterAsync(path, options, wrap, session, plan, metadata, sealedLayout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            plan.Release();
        }
    }

    /// <summary>The append's writer over <paramref name="plan"/>, the reopened rows written.</summary>
    private static async ValueTask<VortexFileWriter> OpenAppendWriterAsync(
        string path,
        VortexWriteOptions? options,
        Func<Stream, long, ISegmentSink>? wrap,
        VortexSession session,
        AppendPlan plan,
        ImmutableDictionary<string, ReadOnlyMemory<byte>> metadata,
        Sealing.SealedLayout? sealedLayout,
        CancellationToken cancellationToken)
    {
        VortexWriteOptions effective = (options ?? VortexWriteOptions.Default).ForAppend(
            plan.BlockRows,
            options is null ? plan.Policy ?? WritePolicy.Auto : options.WritePolicy,
            plan.Statistics is not null && (options?.FileStatistics ?? true),
            options?.IndexBudgetPerMille ?? plan.BudgetPerMille);

        // The file's own metadata carries over; an entry the caller names again takes the new value.
        // What the writer of a sealed file moves to disk is sealed too.
        effective = effective with { Metadata = metadata.SetItems(effective.Metadata), SealScratch = sealedLayout is not null };

        VortexFileWriter writer = wrap is null
            ? OpenAppend(path, plan, effective, session, sealedLayout)
            : await OpenWrappedAsync(path, plan, effective, wrap, session).ConfigureAwait(false);
        writer._appendedPath = path;
        writer._appendOrigin = sealedLayout?.ObjectLength ?? plan.FileLength;

        try
        {
            writer.Resume(plan);
            foreach (RecordBatch batch in plan.Reopened)
            {
                CanonicalArena arena = batch.Arena;
                using (batch)
                {
                    await writer.WriteCoreAsync(arena, batch.RootIndex, seal: false, cancellationToken).ConfigureAwait(false);
                }

                // The owned copy rented from the pool; the writer has taken what it keeps.
                arena.Reset();
            }

            // The chunks the reopened rows went out in are written before the writer is handed back, so that a write the
            // sink refuses fails the append, which truncates the file back to what it was.
            await writer.LandEmissionsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The reopened chunk has not been re-emitted, so a footer written now would drop the
            // original's last chunk from a file that still parses. Abandoning truncates the file
            // back to what it was.
            writer.Abandon();
            await writer.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return writer;
    }

    /// <summary>The refusal of a session that seals what it writes to add plaintext to a plain file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="what">What would have been written: "an append", "an index".</param>
    internal static VortexEncryptionException RefusedPlainAppend(string path, string what) =>
        VortexEncryptionException.Refused(
            $"'{path}' is not sealed, and the session seals every file it writes (VortexSessionOptions.EncryptFiles): {what} would add plaintext to it. Write it again in the session instead.");

    /// <summary>
    /// The append's writer over a pipe on the file's handle, positioned at its end. A sealed file's
    /// pipe starts after its last trailer, through a stage that seals the append as an epoch, while
    /// the writer counts from the plaintext's end.
    /// </summary>
    private static VortexFileWriter OpenAppend(
        string path, AppendPlan plan, VortexWriteOptions options, VortexSession session, Sealing.SealedLayout? sealedLayout)
    {
        Microsoft.Win32.SafeHandles.SafeFileHandle handle = System.IO.File.OpenHandle(
            path, FileMode.Open, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
        FilePipeWriter? pipe = null;
        WriterMemory memory = new WriterMemory(session);
        try
        {
            long origin = sealedLayout?.ObjectLength ?? plan.FileLength;
            if (RandomAccess.GetLength(handle) != origin)
            {
                throw new IOException($"{path} changed while it was being opened for an append.");
            }

            // Planning the append read the file, and may have left it mapped: on Windows a mapping
            // would forbid the rewind an abandoned append cuts the file back with.
            Vorticity.IO.MappedFileCache.ReleaseEverywhere(handle);
            pipe = new FilePipeWriter(handle, origin, new AccountMemoryPool(memory.Account)) { Durable = options.Durable };
            ISegmentSink sink = sealedLayout is null
                ? new PipeSegmentSink(pipe, plan.FileLength)
                : new Sealing.SealingSegmentSink(pipe, sealedLayout, cancellationToken => session.Keys!.UnwrapAsync(sealedLayout.Descriptor, cancellationToken)) { Account = memory.Account };
            VortexFileWriter writer = Create(sink, plan.Schema, options, session, memory);
            writer._filePipe = pipe;
            return writer;
        }
        catch
        {
            if (pipe is null)
            {
                handle.Dispose();
            }
            else
            {
                pipe.Complete();
            }

            // The plan's scratch, which no writer took, goes back with the plan.
            memory.Dispose();
            throw;
        }
    }

    /// <summary>The append's writer over the sink a test builds from the file's stream.</summary>
    private static async ValueTask<VortexFileWriter> OpenWrappedAsync(
        string path, AppendPlan plan, VortexWriteOptions options, Func<Stream, long, ISegmentSink> wrap, VortexSession session)
    {
        FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        try
        {
            if (stream.Length != plan.FileLength)
            {
                throw new IOException($"{path} changed while it was being opened for an append.");
            }

            Vorticity.IO.MappedFileCache.ReleaseEverywhere(stream.SafeFileHandle);
            stream.Seek(0, SeekOrigin.End);
            return Create(wrap(stream, plan.FileLength), plan.Schema, options, session);
        }
        catch
        {
            // The plan's scratch, which no writer took, goes back with the plan.
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Takes over the old file: segments, encodings, chunks, blocks, index runs.</summary>
    private void Resume(AppendPlan plan)
    {
        _started = true;
        _arrayEncodings.Seed(plan.ArrayEncodings);
        foreach (SegmentSpec segment in plan.Segments)
        {
            AddSegment(segment);
        }

        foreach (long rows in plan.KeptChunkRows)
        {
            _chunkRows.Add(rows);
        }

        _rowCount = plan.KeptRows;
        _acceptedRows = plan.KeptRows;
        _carriedRows = plan.Rows - plan.KeptRows;
        _emittedBlocks = plan.Boundary;
        bool[] noZoneMap = new bool[_fieldCount];
        _append = new AppendState
        {
            Old = plan.Columns,
            Reopened = plan.Reopened.Count > 0,
            Boundary = plan.Boundary,
            NoZoneMap = noZoneMap,
        };
        for (int field = 0; field < _fieldCount; field++)
        {
            foreach (int segment in plan.Columns[field].KeptSegments)
            {
                _columnSegments[field].Add(segment);
            }

            foreach ((int chunk, byte[] metadata) in plan.Columns[field].KeptFlatMetadata)
            {
                _flatMetadata.Add(field, chunk, metadata);
            }

            IReadOnlyList<string> kept = plan.Columns[field].KeptEncodings;
            for (int chunk = 0; chunk < kept.Count; chunk++)
            {
                _written[field].Add(kept[chunk]);
            }
            _columns[field].Seed(plan.Columns[field].Blocks, Recut(plan.Columns[field].Strings, field));
            if (plan.Seeds[field] is { } seed)
            {
                _columns[field].SeedPlan(seed);
            }

            noZoneMap[field] = !plan.Columns[field].HasZones && plan.Boundary > 0;
        }

        // The scratch changes hands here: the index writer disposes it, or it is disposed now when
        // there is no index writer to merge anything.
        RunScratch? scratch = plan.AbsorbedScratch;
        plan.AbsorbedScratch = null;
        if (_indexes is null)
        {
            scratch?.Dispose();
            return;
        }

        _indexes.Continue(plan.Entries, plan.Boundary, plan.KeptRows, plan.FileLength, plan.Absorbed, scratch);
    }

    /// <summary>
    /// What an old zone says about its strings: nothing for a zone of nulls, its bounds when it
    /// has a lower one, and <see langword="null"/> — no bounds for the column — otherwise.
    /// </summary>
    private static ZoneString? OldString(ZoneBounds bounds, long zoneRows)
    {
        if (bounds.NullCount >= zoneRows)
        {
            return new ZoneString(false, default, null);
        }

        if (!bounds.HasMin || bounds.Min.Kind != FilterLiteralKind.Bytes)
        {
            return null;
        }

        byte[]? max = bounds.HasMax && bounds.Max.Kind == FilterLiteralKind.Bytes
            ? bounds.Max.BytesValue.ToArray()
            : null;
        return new ZoneString(true, bounds.Min.BytesValue.ToArray(), UpperOrUnknown(max));
    }

    /// <summary>An upper bound as a zone's maximum: none stays none, rather than becoming an empty bound.</summary>
    /// <remarks>
    /// Written out rather than converted: a null array converts to an empty memory, and an empty
    /// maximum is a bound that prunes every non-empty value, where none is a bound that prunes nothing.
    /// </remarks>
    private static ReadOnlyMemory<byte>? UpperOrUnknown(byte[]? bound)
    {
        if (bound is null)
        {
            return null;
        }

        return new ReadOnlyMemory<byte>(bound);
    }

    /// <summary>
    /// The old zones' string bounds cut to this writer's limit. A bound already within it is
    /// itself; a longer one — an old file written with a larger limit — is cut again, which keeps
    /// it a bound: a prefix of a lower bound is one, and the upper bound of an upper bound is one.
    /// </summary>
    private ZoneString?[]? Recut(ZoneString?[]? strings, int field)
    {
        int limit = _columns[field].StringBoundBytes;
        if (strings is null || limit == 0)
        {
            return null;
        }

        bool utf8 = (_isTabular ? _schema.GetField(field) : _schema).Kind == DTypeKind.Utf8;
        ZoneString?[] cut = new ZoneString?[strings.Length];
        for (int i = 0; i < strings.Length; i++)
        {
            if (strings[i] is not { Present: true } zone)
            {
                cut[i] = strings[i];
                continue;
            }

            cut[i] = new ZoneString(
                true,
                StringBounds.LowerBound(zone.Min.Span, limit, utf8),
                zone.Max is not { } max ? null : UpperOrUnknown(StringBounds.UpperBound(max.Span, limit, utf8)));
        }

        return cut;
    }

    /// <summary>
    /// The file statistics of an appended column: the old rows' from the old statistics and zones,
    /// the new rows' from the pass, and the order across the seam decided from the two.
    /// </summary>
    private void AppendStatistics(int field, ref ArrayStatsValues values)
    {
        AppendState append = _append!;
        OldColumn old = append.Old[field];
        ColumnWriter writer = _columns[field];
        BlockStats all = writer.Chunk(0, writer.Blocks.Count);
        BlockStats fresh = writer.Chunk(append.Boundary, writer.Blocks.Count - append.Boundary);
        DType column = Stored(_isTabular ? _schema.GetField(field) : _schema);

        // Nulls: the old blocks' zones are exact, the new blocks' counts too; a float's NaNs where every old zone stated its own.
        if (old.HasZones || append.Boundary == 0)
        {
            values.NullCount = (ulong)all.NullCount;
            if (column.Kind == DTypeKind.Primitive && column.PType.IsFloat() && !all.NansUnknown)
            {
                values.NanCount = (ulong)all.NanCount;
            }
        }

        // Bounds: the old statistics cover every old row, and every old row is in the file.
        FilterLiteral? min = old.Min;
        FilterLiteral? max = old.Max;
        bool freshHasValues = fresh.IsPresent && fresh.NullCount < fresh.Rows;
        if (fresh.HasBounds)
        {
            min = min is { } m ? Lesser(m, fresh.Min) : fresh.Min;
            max = max is { } x ? Greater(x, fresh.Max) : fresh.Max;
        }

        bool oldHasValues = old.NonNull != 0;

        // A decimal past 64 bits among the new rows leaves them no bound, and the old rows' would not hold them.
        bool freshBounded = column.Kind == DTypeKind.Primitive
            || (column.Kind == DTypeKind.Decimal && (fresh.HasBounds || !freshHasValues));
        if (freshBounded && min is { } low && max is { } high && (old.BoundsExact || !oldHasValues))
        {
            values.Min = ScalarProtobuf.SerializeValue(Bound(append.Scalars, column, low));
            values.Max = ScalarProtobuf.SerializeValue(Bound(append.Scalars, column, high));
        }

        // The sum: the old statistic's and the new rows', when no old row was read again with these.
        if (old.Rows + fresh.Rows == all.Rows && (old.Sum is not null || !oldHasValues) && (fresh.HasSum || !freshHasValues) && column.Kind is DTypeKind.Primitive or DTypeKind.Decimal)
        {
            bool isUnsigned = column.Kind == DTypeKind.Primitive && column.PType.IsUnsignedInteger();
            BlockStats whole = default;
            whole.AddSum(old.Sum ?? 0, isUnsigned);
            whole.AddSum(fresh.HasSum ? fresh.Sum : 0, isUnsigned);
            if (whole.HasSum && (oldHasValues || freshHasValues))
            {
                values.Sum = SumValue(append.Scalars, column, isUnsigned ? unchecked((ulong)whole.TotalBytes) : whole.TotalBytes);
            }
        }

        (values.IsSorted, values.IsStrictSorted) = Order(old, fresh);
    }


    /// <summary>Whether the file is sorted across the seam, from the two halves.</summary>
    private (bool? Sorted, bool? Strict) Order(OldColumn old, BlockStats fresh)
    {
        bool? oldSorted = old.Sorted;
        bool? oldStrict = old.Strict;
        bool? newSorted = fresh.IsPresent ? fresh.IsSorted : true;
        bool? newStrict = fresh.IsPresent ? fresh.IsStrictSorted : true;
        if (oldSorted is null || newSorted is null)
        {
            return (null, null);
        }

        if (_append!.Reopened || _append.Boundary == 0)
        {
            // The re-opened chunk is written again, so the seam is inside the new half, and the old
            // half's own order covers the seam before it.
            return (oldSorted.Value && newSorted.Value, AndNullable(oldStrict, newStrict));
        }

        if (!oldSorted.Value || !newSorted.Value)
        {
            return (false, false);
        }

        if (old.NonNull < 0)
        {
            return (null, null);
        }

        // A null sorts below every value: one after the old values unsorts the file.
        if (fresh.NullCount > 0 && old.NonNull > 0)
        {
            return (false, false);
        }

        if (old.NonNull == 0)
        {
            // Only nulls before: sorted; strict unless a null meets a null.
            bool repeat = old.Rows > 0 && fresh.NullCount > 0;
            return (true, AndNullable(oldStrict, newStrict) is { } s ? s && !repeat : null);
        }

        if (old.Max is not { } last || !fresh.HasBounds || !old.BoundsExact)
        {
            return (null, null);
        }

        int seam = Compare(last, fresh.Min);
        bool sorted = seam <= 0;
        bool? strict = AndNullable(oldStrict, newStrict) is { } both ? both && seam < 0 : null;
        return (sorted, sorted ? strict : false);
    }

    private static bool? AndNullable(bool? a, bool? b) => a is null || b is null ? null : a.Value && b.Value;

    private static int Compare(FilterLiteral a, FilterLiteral b) => a.Kind switch
    {
        FilterLiteralKind.Signed => a.SignedValue.CompareTo(b.SignedValue),
        FilterLiteralKind.Unsigned => a.UnsignedValue.CompareTo(b.UnsignedValue),
        _ => a.FloatValue.CompareTo(b.FloatValue),
    };

    private static FilterLiteral Lesser(FilterLiteral a, FilterLiteral b) => Compare(a, b) <= 0 ? a : b;

    private static FilterLiteral Greater(FilterLiteral a, FilterLiteral b) => Compare(a, b) >= 0 ? a : b;

    /// <summary>What an append takes from the old file, read before a byte of it is written.</summary>
    internal sealed class AppendPlan
    {
        internal required DType Schema { get; init; }

        internal required long FileLength { get; init; }

        internal required int BlockRows { get; init; }

        internal required int Boundary { get; init; }

        /// <summary>The file's rows: those kept, then those of the chunk written again.</summary>
        internal required long Rows { get; init; }

        internal required long KeptRows { get; init; }

        internal required List<long> KeptChunkRows { get; init; }

        internal required List<string> ArrayEncodings { get; init; }

        internal required List<SegmentSpec> Segments { get; init; }

        internal required OldColumn[] Columns { get; init; }

        /// <summary>Per column, the plan its last chunk was written with, or none.</summary>
        internal required PlanSeed?[] Seeds { get; init; }

        internal required List<RecordBatch> Reopened { get; init; }

        /// <summary>The arenas the reopened rows are copied into, reset by <see cref="Release"/> whether written or not.</summary>
        internal List<CanonicalArena> ReopenedArenas { get; init; } = [];

        /// <summary>The account the reopened rows count under until <see cref="Release"/>, or none when no chunk is reopened.</summary>
        internal WriterMemory? ReopenedMemory { get; init; }

        internal required IReadOnlyList<IndexEntry> Entries { get; init; }

        internal WritePolicy? Policy { get; init; }

        internal int BudgetPerMille { get; init; } = IndexDirectory.DefaultBudgetPerMille;

        internal FileStatistics? Statistics { get; init; }

        /// <summary>The entries whose tail of runs was read back to be merged.</summary>
        internal List<AbsorbedEntry>? Absorbed { get; init; }

        /// <summary>Where those runs lie, until the writer takes it; disposed with the writer.</summary>
        internal RunScratch? AbsorbedScratch { get; set; }

        /// <summary>Reads what the append takes from <paramref name="file"/>.</summary>
        /// <param name="file">The file, open.</param>
        /// <param name="options">The append's options, or null.</param>
        /// <param name="sealScratch">Whether the run tails read back for a merge go to a sealed scratch: those of a sealed file do.</param>
        /// <param name="cancellationToken">Cancels the reads.</param>
        internal static async ValueTask<AppendPlan> ReadAsync(
            VortexFile file, VortexWriteOptions? options, bool sealScratch, CancellationToken cancellationToken)
        {
            DType schema = file.DType;
            if (schema.IsDefault || schema.Kind != DTypeKind.Struct)
            {
                throw Refused("its root is not a struct of columns");
            }

            // The root's validity is a layout of its own beside the columns, which an append would have to carry on as it
            // carries the columns' chunks.
            if (schema.IsNullable)
            {
                throw Refused("its root is a nullable struct, whose rows' validity an append does not carry on");
            }

            // An append keeps the columns chunked alike, which is what it can append to.
            if (options is { ColumnChunkTargetBytes.IsEmpty: false })
            {
                throw Refused("the options give columns chunks of their own, and an append chunks them alike");
            }

            LayoutTree tree = file.LayoutTree;
            int fields = schema.FieldCount;
            List<(LayoutNode Flat, long Start)>[] chunks = new List<(LayoutNode, long)>[fields];
            long zoneLength = 0;
            bool[] zoned = new bool[fields];
            for (int field = 0; field < fields; field++)
            {
                (chunks[field], long length) = ColumnChunks(tree, field);
                zoned[field] = length > 0;
                if (length > 0)
                {
                    if (zoneLength != 0 && zoneLength != length)
                    {
                        throw Refused("its columns have different zone lengths");
                    }

                    zoneLength = length;
                }

                if (field > 0 && !SameChunks(chunks[0], chunks[field]))
                {
                    throw Refused("its columns are not chunked alike");
                }
            }

            int blockRows = zoneLength > 0
                ? checked((int)zoneLength)
                : options?.RowBlockSize ?? VortexWriteOptions.Default.RowBlockSize ?? 0;
            if (blockRows <= 0)
            {
                throw Refused("it has no block length: no zone map, and no RowBlockSize to take one from");
            }

            long rows = file.RowCount;
            List<(LayoutNode Flat, long Start)> first = chunks[0];
            bool reopen = rows % blockRows != 0 && first.Count > 0;
            int keptChunks = reopen ? first.Count - 1 : first.Count;
            long keptRows = reopen ? first[^1].Start : rows;
            for (int c = 1; c < keptChunks; c++)
            {
                if (first[c].Start % blockRows != 0)
                {
                    throw Refused($"its chunk at row {first[c].Start} does not start a block of {blockRows}");
                }
            }

            if (keptRows % blockRows != 0)
            {
                throw Refused($"its last kept chunk ends at row {keptRows}, inside a block of {blockRows}");
            }

            int boundary = checked((int)(keptRows / blockRows));

            // The old zones, for the blocks kept.
            IndexDirectory? directory = file.HasIndexDirectory
                ? await file.ReadIndexDirectoryAsync(cancellationToken).ConfigureAwait(false)
                : null;
            HashSet<int>[] dictBlocks = DictBlocks(directory, schema, boundary);
            OldColumn[] columns = new OldColumn[fields];
            ZonePruner? zones = null;
            if (boundary > 0 && zoneLength > 0)
            {
                VortexExpr every = NoneNull(schema, 0, fields);
                zones = (await ZonePruningPlan.PlanAsync(file, tree, every, cancellationToken).ConfigureAwait(false)).Zones;
            }

            List<string> encodings = new List<string>(file.ArrayEncodingCount);
            for (int i = 0; i < file.ArrayEncodingCount; i++)
            {
                encodings.Add(file.GetArrayEncodingId(i));
            }

            FileStatistics? statistics = file.HasFileStatistics ? file.FileStatistics : null;
            for (int field = 0; field < fields; field++)
            {
                DType dtype = schema.GetField(field);
                ZoneColumn? column = zones?.Column(schema.GetFieldName(field));
                BlockStats[] blocks = new BlockStats[boundary];
                bool hasZones = column is { HasStatistics: true } && zoned[field];
                ZoneString?[]? strings = dtype.Kind is (DTypeKind.Utf8 or DTypeKind.Binary)
                    ? new ZoneString?[boundary]
                    : null;

                // An extension over a number is bounded as its storage is.
                bool bounded = Stored(dtype).Kind is DTypeKind.Primitive or DTypeKind.Decimal;
                for (int z = 0; z < boundary; z++)
                {
                    long zoneRows = Math.Min(blockRows, rows - ((long)z * blockRows));
                    byte scheme = dictBlocks[field].Contains(z) ? (byte)(ColumnScheme.Dict + 1) : (byte)0;
                    if (!hasZones)
                    {
                        blocks[z] = BlockStats.Summary(zoneRows, 0, bounded, null, null, scheme);
                        continue;
                    }

                    ZoneBounds bounds = column!.Bounds(z);
                    if (!bounds.HasNullCount)
                    {
                        hasZones = false;
                        blocks[z] = BlockStats.Summary(zoneRows, 0, bounded, null, null, scheme);
                        continue;
                    }

                    bool exact = bounds.IsExact && bounds.HasMin && bounds.HasMax;
                    blocks[z] = BlockStats.Summary(
                        zoneRows, bounds.NullCount, bounded,
                        exact ? bounds.Min : null, exact ? bounds.Max : null, scheme, bounds.HasNanCount ? bounds.NanCount : null);
                    if (strings is not null)
                    {
                        strings[z] = OldString(bounds, zoneRows);
                    }
                }

                columns[field] = OldColumn.From(statistics, field, Stored(dtype).Kind == DTypeKind.Decimal, rows, hasZones, blocks, chunks[field], keptChunks);
                columns[field].Strings = hasZones ? strings : null;
            }

            // The report's entry of each chunk kept, from the tail of its segment: every column's
            // chunks in one request, a read per chunk and column that a cold file serves at the
            // device's latency each when they are asked for one after the other.
            List<(LayoutNode Flat, DType DType)> keptFlats = new List<(LayoutNode, DType)>(fields * keptChunks);
            for (int field = 0; field < fields; field++)
            {
                for (int c = 0; c < keptChunks; c++)
                {
                    keptFlats.Add((chunks[field][c].Flat, schema.GetField(field)));
                }
            }

            string[] keptLabels = await WrittenAs.ReadManyAsync(file, keptFlats, encodings, cancellationToken).ConfigureAwait(false);
            for (int field = 0; field < fields; field++)
            {
                columns[field].KeptEncodings = keptLabels.AsSpan(field * keptChunks, keptChunks).ToArray();
            }

            // The re-opened chunk, owned: the file is closed before the append writes. Its blocks count in a work
            // of the append's own until the writer has absorbed them, when the plan gives them back and closes it; a
            // failure before gives them back here. Closed by the collector alone, it was left to a finalizer.
            List<RecordBatch> reopened = [];
            List<CanonicalArena> reopenedArenas = [];
            WriterMemory? reopening = reopen ? new WriterMemory(file.Session) : null;
            RunScratch? scratch = null;
            try
            {
                if (reopening is not null)
                {
                    await foreach (RecordBatch batch in file.ScanBuilder()
                        .Rows(new RowRange(keptRows, rows))
                        .WithPruning(false)
                        .WithIndexes(false)
                        .ExecuteAsync()
                        .WithCancellation(cancellationToken)
                        .ConfigureAwait(false))
                    {
                        CanonicalArena owned = new CanonicalArena(64, reopening.Account);
                        reopenedArenas.Add(owned);
                        int root = owned.CopyFrom(batch.Arena, batch.RootIndex);
                        reopened.Add(new RecordBatch(owned, root, batch.StartRow));
                    }
                }

                List<long> keptChunkRows = [];
                for (int c = 0; c < keptChunks; c++)
                {
                    long end = c + 1 < first.Count ? first[c + 1].Start : rows;
                    keptChunkRows.Add(end - first[c].Start);
                }

                // The run tails the append will merge are read now, while the file is still open for
                // reading, into a scratch the writer takes over.
                List<AbsorbedEntry>? absorbed = null;
                if (directory is { Entries.Count: > 0 })
                {
                    scratch = new RunScratch(
                        options?.ScratchMemoryBytes ?? IndexWriter.DefaultScratchMemoryBytes, options?.ScratchDirectory, sealScratch);
                    absorbed = await RunAbsorb.ReadAsync(file, directory.Entries, boundary, scratch, cancellationToken).ConfigureAwait(false);
                    if (absorbed.Count == 0)
                    {
                        scratch.Dispose();
                        scratch = null;
                        absorbed = null;
                    }
                }

                // Read before the plan is made, so that its failure disposes the scratch as the others' do.
                PlanSeed?[] seeds = await SeedsAsync(file, schema, chunks, cancellationToken).ConfigureAwait(false);
                return new AppendPlan
                {
                    Schema = schema,
                    FileLength = file.FileLength,
                    BlockRows = blockRows,
                    Boundary = boundary,
                    Rows = rows,
                    KeptRows = keptRows,
                    KeptChunkRows = keptChunkRows,
                    ArrayEncodings = encodings,
                    Segments = [.. file.SegmentSpecs],
                    Columns = columns,
                    Seeds = seeds,
                    Reopened = reopened,
                    ReopenedArenas = reopenedArenas,
                    ReopenedMemory = reopening,
                    Entries = directory?.Entries ?? [],
                    Policy = directory?.Policy,
                    BudgetPerMille = directory?.BudgetPerMille ?? IndexDirectory.DefaultBudgetPerMille,
                    Statistics = statistics,
                    Absorbed = absorbed,
                    AbsorbedScratch = scratch,
                };
            }
            catch
            {
                scratch?.Dispose();
                ReleaseReopened(reopenedArenas, reopening);
                throw;
            }
        }

        /// <summary>
        /// Gives back what the plan holds that the writer did not take: the reopened rows' blocks, written or not, their
        /// account, and the scratch of the run tails while no writer took it. Called once the append's writer is made and has
        /// written the reopened rows, or failed to.
        /// </summary>
        internal void Release()
        {
            ReleaseReopened(ReopenedArenas, ReopenedMemory);
            RunScratch? scratch = AbsorbedScratch;
            AbsorbedScratch = null;
            scratch?.Dispose();
        }

        /// <summary>Resets <paramref name="arenas"/>, a reset arena untouched, then gives back <paramref name="memory"/>.</summary>
        private static void ReleaseReopened(List<CanonicalArena> arenas, WriterMemory? memory)
        {
            foreach (CanonicalArena arena in arenas)
            {
                arena.Reset();
            }

            memory?.Dispose();
        }

        /// <summary>
        /// Per column, the plan its last chunk was written with: one segment read per column, the
        /// chunk's encoding tree and nothing it points at.
        /// </summary>
        private static async ValueTask<PlanSeed?[]> SeedsAsync(
            VortexFile file, DType schema, List<(LayoutNode Flat, long Start)>[] chunks,
            CancellationToken cancellationToken)
        {
            PlanSeed?[] seeds = new PlanSeed?[chunks.Length];
            List<LayoutNode> lasts = new List<LayoutNode>(chunks.Length);
            List<int> owners = new List<int>(chunks.Length);
            for (int field = 0; field < chunks.Length; field++)
            {
                if (chunks[field].Count > 0)
                {
                    lasts.Add(chunks[field][^1].Flat);
                    owners.Add(field);
                }
            }

            // Every column's last tree read in one request, where each was a round trip in turn.
            await file.VisitArrayTreesAsync(
                lasts, new ArrayNodeArena(), (seeds, owners, schema),
                static (held, at, tree) => held.seeds[held.owners[at]] = PlanSeed.Of(tree.Root, held.schema.GetField(held.owners[at])),
                cancellationToken).ConfigureAwait(false);
            return seeds;
        }

        /// <summary>
        /// What one flat chunk of a column was written as, from its array tree alone: the tree its
        /// layout inlines, or the tail of its segment.
        /// </summary>
        /// <param name="file">The file.</param>
        /// <param name="flat">The chunk's flat layout.</param>
        /// <param name="dtype">The column's dtype.</param>
        /// <param name="tree">An arena the tree is loaded into, which the seed does not keep.</param>
        /// <param name="cancellationToken">Cancels the read.</param>
        internal static async ValueTask<PlanSeed?> SeedAsync(
            VortexFile file, LayoutNode flat, DType dtype, ArrayNodeArena tree, CancellationToken cancellationToken)
        {
            await file.LoadArrayTreeAsync(flat, tree, cancellationToken).ConfigureAwait(false);
            return PlanSeed.Of(tree.Root, dtype);
        }

        /// <summary>
        /// That no column in <c>[<paramref name="first"/>, <paramref name="end"/>)</c> is null, halving
        /// the range at each level so that the filter nests as deep as the logarithm of its width.
        /// </summary>
        private static VortexExpr NoneNull(DType schema, int first, int end)
        {
            if (end - first == 1)
            {
                return Expr.IsNotNull(Expr.Field(schema.GetFieldName(first)));
            }

            int middle = first + ((end - first) / 2);
            return Expr.And(NoneNull(schema, first, middle), NoneNull(schema, middle, end));
        }

        /// <summary>
        /// Per column, the blocks a dictionary probe claimed among the <paramref name="kept"/> the append keeps: a run's end
        /// is the file's to say, and a run past the blocks kept would have every block to 2^31 set.
        /// </summary>
        private static HashSet<int>[] DictBlocks(IndexDirectory? directory, DType schema, int kept)
        {
            HashSet<int>[] blocks = new HashSet<int>[schema.FieldCount];
            for (int i = 0; i < blocks.Length; i++)
            {
                blocks[i] = [];
            }

            foreach (IndexEntry entry in directory?.Entries ?? [])
            {
                if (entry.Kind != IndexKinds.DictProbe || entry.ColumnPath.Count != 1 || entry.ColumnPath[0] >= (uint)blocks.Length)
                {
                    continue;
                }

                foreach (IndexRun run in entry.Runs)
                {
                    for (ulong b = run.FirstBlock; b < run.EndBlock && b < (ulong)kept; b++)
                    {
                        blocks[entry.ColumnPath[0]].Add((int)b);
                    }
                }
            }

            return blocks;
        }

        /// <summary>A column's flat chunks with their first rows, and its zone length (0 when unzoned).</summary>
        /// <param name="tree">The file's layout.</param>
        /// <param name="field">The column.</param>
        /// <param name="refuse">What a shape this cannot continue throws; an append's refusal when null.</param>
        internal static (List<(LayoutNode Flat, long Start)> Chunks, long ZoneLength) ColumnChunks(
            LayoutTree tree, int field, Func<string, VortexUnsupportedException>? refuse = null)
        {
            (LayoutNode node, long zoneLength) = ColumnNode(tree, field, refuse);
            return (ChunksOf(node), zoneLength);
        }

        /// <summary>
        /// A column's flat chunks with their first rows, as <see cref="ColumnChunks"/> gives them; false, and no exception, when
        /// the column is laid out otherwise than in chunks of one flat segment each: what a reader that reads such chunks when
        /// there are some asks of every column, at every scan.
        /// </summary>
        internal static bool TryColumnChunks(LayoutTree tree, int field, [NotNullWhen(true)] out List<(LayoutNode Flat, long Start)>? chunks)
        {
            if (Shape(tree, field, codes: false, out LayoutNode node, out _, out _) != ColumnShape.Chunks)
            {
                chunks = null;
                return false;
            }

            chunks = ChunksOf(node);
            return true;
        }

        /// <summary>
        /// The layout that holds a column's flat chunks, its chunks checked, and its zone length (0
        /// when unzoned): a chunked layout, or the one flat layout of a column written whole.
        /// </summary>
        /// <param name="tree">The file's layout.</param>
        /// <param name="field">The column.</param>
        /// <param name="refuse">What a shape this cannot continue throws; an append's refusal when null.</param>
        /// <param name="codes">
        /// Whether a column written against an object dictionary gives its codes' chunks, which hold its rows, as a reader of
        /// its chunks takes them; an append, which would write rows the dictionary lacks, refuses it.
        /// </param>
        internal static (LayoutNode Node, long ZoneLength) ColumnNode(
            LayoutTree tree, int field, Func<string, VortexUnsupportedException>? refuse = null, bool codes = false)
        {
            refuse ??= Refused;
            return Shape(tree, field, codes, out LayoutNode node, out long zoneLength, out LayoutNode other) switch
            {
                ColumnShape.Chunks => (node, zoneLength),
                ColumnShape.NotAStruct => throw refuse("its root layout is not a struct of columns"),
                ColumnShape.OtherLayout => throw refuse($"column {field} is a {node.EncodingIdText} layout, not chunks of flat segments"),
                _ => throw refuse($"a chunk of column {field} is a {other.EncodingIdText} layout, not one flat segment"),
            };
        }

        /// <summary>What a column is laid out as, apart from the chunks of one flat segment each a reader of chunks takes.</summary>
        private enum ColumnShape
        {
            Chunks,
            NotAStruct,
            OtherLayout,
            OtherChunk,
        }

        /// <summary>
        /// The shape of column <paramref name="field"/>: <paramref name="node"/> the layout that holds its chunks and its zone
        /// length when it is chunks of one flat segment each, the layout that is not otherwise, and the chunk that is not
        /// one flat segment in <paramref name="other"/>.
        /// </summary>
        private static ColumnShape Shape(LayoutTree tree, int field, bool codes, out LayoutNode node, out long zoneLength, out LayoutNode other)
        {
            other = default;
            zoneLength = 0;
            LayoutNode root = tree.Root;
            node = root;
            if (root.Encoding != LayoutEncodingId.Struct || field + (root.DType.IsNullable ? 1 : 0) >= root.ChildCount)
            {
                return ColumnShape.NotAStruct;
            }

            node = root.GetChild(field + (root.DType.IsNullable ? 1 : 0));
            if (node.Encoding == LayoutEncodingId.Zoned && node.ChildCount == 2)
            {
                if (node.TryGetZoneMap(out ZoneMap map))
                {
                    zoneLength = map.ZoneLength;
                }

                node = node.GetChild(0);
            }

            if (codes && node.Encoding == LayoutEncodingId.Dict && node.ChildCount == 2)
            {
                node = node.GetChild(1);
            }

            if (node.Encoding == LayoutEncodingId.Flat && node.Segments.Length == 1)
            {
                return ColumnShape.Chunks;
            }

            if (node.Encoding != LayoutEncodingId.Chunked)
            {
                return ColumnShape.OtherLayout;
            }

            for (int i = 0; i < node.ChildCount; i++)
            {
                LayoutNode chunk = node.GetChild(i);
                if (chunk.Encoding != LayoutEncodingId.Flat || chunk.Segments.Length != 1)
                {
                    other = chunk;
                    return ColumnShape.OtherChunk;
                }
            }

            return ColumnShape.Chunks;
        }

        /// <summary>The flat chunks of a column's layout as <see cref="ColumnNode"/> gave it, each with its first row.</summary>
        private static List<(LayoutNode Flat, long Start)> ChunksOf(LayoutNode node)
        {
            List<(LayoutNode, long)> chunks = new List<(LayoutNode, long)>(ChunkCount(node));
            for (int i = 0; i < ChunkCount(node); i++)
            {
                chunks.Add((Chunk(node, i), ChunkStart(node, i)));
            }

            return chunks;
        }

        /// <summary>The chunks of a column's layout as <see cref="ColumnNode"/> gave it.</summary>
        internal static int ChunkCount(LayoutNode node) => node.Encoding == LayoutEncodingId.Chunked ? node.ChildCount : 1;

        /// <summary>A chunk's flat layout, from a column's layout as <see cref="ColumnNode"/> gave it.</summary>
        internal static LayoutNode Chunk(LayoutNode node, int chunk) =>
            node.Encoding == LayoutEncodingId.Chunked ? node.GetChild(chunk) : node;

        /// <summary>A chunk's first row, from a column's layout as <see cref="ColumnNode"/> gave it.</summary>
        internal static long ChunkStart(LayoutNode node, int chunk) =>
            node.Encoding == LayoutEncodingId.Chunked ? node.ChunkOffsets[chunk] : 0;

        internal static bool SameChunks(List<(LayoutNode Flat, long Start)> a, List<(LayoutNode Flat, long Start)> b)
        {
            if (a.Count != b.Count)
            {
                return false;
            }

            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].Start != b[i].Start)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Whether two columns' layouts, as <see cref="ColumnNode"/> gave them, start their chunks at the same rows.</summary>
        internal static bool SameChunks(LayoutNode a, LayoutNode b)
        {
            int count = ChunkCount(a);
            if (count != ChunkCount(b))
            {
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                if (ChunkStart(a, i) != ChunkStart(b, i))
                {
                    return false;
                }
            }

            return true;
        }

        internal static VortexUnsupportedException Refused(string why) =>
            new VortexUnsupportedException(
                "append",
                ComponentKind.Feature,
                $"This file cannot be appended to: {why}. Rewrite it instead.");
    }

    /// <summary>What the old file says of one column.</summary>
    internal sealed class OldColumn
    {
        internal required BlockStats[] Blocks { get; init; }

        /// <summary>
        /// A string column's old zone bounds as the old file stored them, one per kept block, or
        /// <see langword="null"/> when the old zones carry none. An entry is <see langword="null"/>
        /// when that zone has values and no lower bound.
        /// </summary>
        internal ZoneString?[]? Strings { get; set; }

        internal required List<int> KeptSegments { get; init; }

        /// <summary>The metadata of each kept chunk's flat layout that has any, with its chunk, which the new layout keeps.</summary>
        internal List<(int Chunk, byte[] Metadata)> KeptFlatMetadata { get; init; } = [];

        /// <summary>What each kept chunk's values were written as, for the report.</summary>
        internal IReadOnlyList<string> KeptEncodings { get; set; } = [];

        internal required bool HasZones { get; init; }

        internal required long Rows { get; init; }

        internal long NonNull { get; init; }

        internal FilterLiteral? Min { get; init; }

        internal FilterLiteral? Max { get; init; }

        internal bool BoundsExact { get; init; }

        /// <summary>The old file's sum of an integer or a decimal column; null when it states none in 64 bits.</summary>
        internal Int128? Sum { get; init; }

        internal bool? Sorted { get; init; }

        internal bool? Strict { get; init; }

        internal static OldColumn From(
            FileStatistics? statistics, int field, bool isDecimal, long rows, bool hasZones, BlockStats[] blocks,
            List<(LayoutNode Flat, long Start)> chunks, int keptChunks)
        {
            List<int> segments = new List<int>(keptChunks);
            List<(int Chunk, byte[] Metadata)> flatMetadata = [];
            for (int c = 0; c < keptChunks; c++)
            {
                segments.Add(checked((int)chunks[c].Flat.Segments[0]));
                ReadOnlySpan<byte> metadata = chunks[c].Flat.Metadata;
                if (!metadata.IsEmpty)
                {
                    flatMetadata.Add((c, metadata.ToArray()));
                }
            }

            long nulls = -1;
            FilterLiteral? min = null;
            FilterLiteral? max = null;
            bool exact = false;
            Int128? sum = null;
            bool? sorted = null;
            bool? strict = null;
            if (statistics is not null && field < statistics.FieldCount)
            {
                FieldStatistics stats = statistics.GetField(field);
                if (stats.TryGetStoredNullCount(out ulong n))
                {
                    nulls = (long)Math.Min(n, (ulong)rows);
                }

                if (stats.HasMin && stats.HasMax
                    && FileStatisticsPruner.TryLiteral(stats.Min, isDecimal, out FilterLiteral low)
                    && FileStatisticsPruner.TryLiteral(stats.Max, isDecimal, out FilterLiteral high)
                    && low.Kind is FilterLiteralKind.Signed or FilterLiteralKind.Unsigned or FilterLiteralKind.Float
                    && high.Kind == low.Kind)
                {
                    min = low;
                    max = high;
                    exact = stats.MinPrecision == StatPrecision.Exact && stats.MaxPrecision == StatPrecision.Exact;
                }

                if (stats.HasSum && FileStatisticsPruner.TryLiteral(stats.Sum, isDecimal, out FilterLiteral total))
                {
                    sum = total.Kind switch
                    {
                        FilterLiteralKind.Signed => total.SignedValue,
                        FilterLiteralKind.Unsigned => total.UnsignedValue,
                        _ => null,
                    };
                }

                if (stats.TryGetIsSorted(out bool s))
                {
                    sorted = s;
                }

                if (stats.TryGetIsStrictSorted(out bool t))
                {
                    strict = t;
                }
            }

            return new OldColumn
            {
                Blocks = blocks,
                KeptSegments = segments,
                KeptFlatMetadata = flatMetadata,
                HasZones = hasZones,
                Rows = rows,
                NonNull = nulls < 0 ? -1 : rows - nulls,
                Min = min,
                Max = max,
                BoundsExact = exact,
                Sum = sum,
                Sorted = sorted,
                Strict = strict,
            };
        }
    }
}
