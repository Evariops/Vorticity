using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Editions;
using Vorticity.File;
using Vorticity.Indexes;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Serialization.Schemas;
using Vorticity.Types;
using Vorticity.Types.Serialization;
using Vorticity.Writing;

namespace Vorticity;

/// <summary>
/// An index fragment — runs, a directory bound to the file, a trailer — and what building it did.
/// Every offset in it counts from its first byte, so it may be stored anywhere.
/// </summary>
/// <param name="Bytes">The fragment, whole; a reader takes it through <see cref="VortexOpenOptions.IndexFragments"/>.</param>
/// <param name="Reports">What became of every index the policy asked for.</param>
public sealed record IndexFragment(ReadOnlyMemory<byte> Bytes, IReadOnlyList<IndexWriteReport> Reports);

/// <summary>Builds indexes over a file that already exists; no data byte moves.</summary>
/// <remarks>
/// <para>
/// The rows are read back and go through the builders as they would have on the write. The policy
/// is the writer's, with its budget, its key encoder and its <c>required</c> indexes, the budget
/// measured against the file's own bytes.
/// </para>
/// <para>
/// The members that take a path work in <see cref="VortexSession.Default"/>. A sealed file is indexed
/// through a session whose keyring holds its key, with <see cref="VortexSession.AppendIndexesAsync"/>
/// and <see cref="VortexSession.BuildFragmentAsync"/>: the runs appended to it are sealed as an epoch
/// of its own, and a fragment built from it, or in a session that seals what it writes, is sealed too.
/// </para>
/// </remarks>
public static class VortexFileIndexer
{
    // Shared, because nothing writes to it and the sink takes memory rather than a span.
    private static readonly byte[] Padding = new byte[VortexLimits.MaxAlignment];

    /// <summary>
    /// Indexes the file at <paramref name="path"/> under <paramref name="policy"/> and appends the
    /// runs behind it, with a new index directory, footer and postscript over the same data.
    /// </summary>
    /// <param name="path">A file this library wrote, or one of the same shape: a struct of chunked flat columns.</param>
    /// <param name="policy">
    /// What to build. An index the file already has is kept, unless one of the same kind on the same
    /// column is built, which replaces it.
    /// </param>
    /// <param name="cancellationToken">Cancels the read and the build; the copy behind the file, once begun, completes.</param>
    /// <returns>What became of every index the policy asked for, built or abandoned with its reason.</returns>
    /// <remarks>
    /// The runs are built beside the file and copied behind it only once they are whole, so a
    /// failure leaves the file as it was. The file takes a new identity: an index fragment built
    /// for the old bytes does not describe the new ones. The runs lie in a file named after it,
    /// <c>.indexing-</c> and an id behind its name, deleted at the end whatever became of the call:
    /// a process that dies meanwhile leaves it, and it can then be deleted, the file being as it was
    /// or whole with its indexes.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The policy names a column the file does not have.</exception>
    /// <exception cref="VortexException">An index the policy marked required was not built; the file is left as it was.</exception>
    /// <exception cref="VortexFormatException">The file is malformed, or has a torn tail.</exception>
    /// <exception cref="VortexUnsupportedException">The file's layout is not one this library can index.</exception>
    /// <exception cref="IOException">The file changed while it was being indexed, or could not be written.</exception>
    public static ValueTask<IReadOnlyList<IndexWriteReport>> AppendIndexesAsync(
        string path, IndexPolicy policy, CancellationToken cancellationToken = default) =>
        AppendIndexesAsync(path, policy, VortexSession.Default, cancellationToken);

    /// <summary>The same indexing, of a file opened in <paramref name="session"/>.</summary>
    internal static ValueTask<IReadOnlyList<IndexWriteReport>> AppendIndexesAsync(
        string path, IndexPolicy policy, VortexSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(policy);
        return AppendCoreAsync(path, policy.ToWritePolicy(), OptionsOf(policy), policy, session, cancellationToken);
    }

    /// <summary>
    /// Indexes the rows <paramref name="rows"/> of the file at <paramref name="path"/> under
    /// <paramref name="policy"/> into a fragment, leaving the file untouched.
    /// </summary>
    /// <param name="path">The file, read and never written.</param>
    /// <param name="policy">What to build.</param>
    /// <param name="rows">
    /// The rows to index, whole blocks: from a block boundary to a block boundary, or to the file's
    /// end; null for the whole file.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The fragment, and what became of every index the policy asked for.</returns>
    /// <remarks>
    /// A reader adds the fragment to the file's own indexes with
    /// <see cref="VortexOpenOptions.IndexFragments"/>. It is bound to the file by the file's
    /// identity, or, for a file written without one, by its length and last write time, taken now
    /// and compared again at each open. A fragment over a range covers only the blocks of that
    /// range, so a key cursor refuses its entries until fragments cover the whole file.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The policy names a column the file does not have.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="rows"/> is empty, past the file, or not whole blocks.</exception>
    /// <exception cref="VortexException">An index the policy marked required was not built.</exception>
    /// <exception cref="VortexFormatException">The file is malformed, or has a torn tail.</exception>
    /// <exception cref="VortexUnsupportedException">The file's layout is not one this library can index.</exception>
    public static ValueTask<IndexFragment> BuildFragmentAsync(
        string path, IndexPolicy policy, RowRange? rows = null, CancellationToken cancellationToken = default) =>
        BuildFragmentAsync(path, policy, rows, VortexSession.Default, cancellationToken);

    /// <summary>The same fragment, of a file opened in <paramref name="session"/>.</summary>
    internal static async ValueTask<IndexFragment> BuildFragmentAsync(
        string path, IndexPolicy policy, RowRange? rows, VortexSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(policy);
        VortexFile file = await session.OpenAsync(path, null, cancellationToken).ConfigureAwait(false);
        await using (file.ConfigureAwait(false))
        {
            string? token = file.StoredIdentity is null ? IndexContainer.TokenOf(path) : null;
            return await FragmentCoreAsync(
                file, policy.ToWritePolicy(), rows ?? new RowRange(0, file.RowCount), token, null, OptionsOf(policy), policy,
                SealsFragment(file), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Indexes the rows <paramref name="rows"/> of an open file under <paramref name="policy"/> into
    /// a fragment, bound to the file by its identity.
    /// </summary>
    /// <param name="file">The file, open; it is read, never written, and stays open.</param>
    /// <param name="policy">What to build.</param>
    /// <param name="rows">
    /// The rows to index, whole blocks: from a block boundary to a block boundary, or to the file's
    /// end; null for the whole file.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The fragment, and what became of every index the policy asked for.</returns>
    /// <remarks>
    /// As <see cref="BuildFragmentAsync(string, IndexPolicy, RowRange?, CancellationToken)"/>, for a
    /// file whose bytes come from anywhere: the store, a cache, memory. The fragment of a sealed file,
    /// or of a file opened in a session that seals what it writes, is sealed under that session's keys.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">
    /// The file carries no identity to bind the fragment to, or the policy names a column the file
    /// does not have.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="rows"/> is empty, past the file, or not whole blocks.</exception>
    /// <exception cref="VortexException">An index the policy marked required was not built.</exception>
    /// <exception cref="VortexFormatException">The file opened at a version before a torn tail.</exception>
    /// <exception cref="VortexUnsupportedException">The file's layout is not one this library can index.</exception>
    public static ValueTask<IndexFragment> BuildFragmentAsync(
        VortexFile file, IndexPolicy policy, RowRange? rows = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(policy);
        return FragmentCoreAsync(
            file, policy.ToWritePolicy(), rows ?? new RowRange(0, file.RowCount), null, null, OptionsOf(policy), policy,
            SealsFragment(file), cancellationToken);
    }

    /// <summary>
    /// Indexes <paramref name="path"/> under <paramref name="policy"/> and appends the runs, with a
    /// new directory, footer and postscript over the same data segments.
    /// </summary>
    /// <param name="path">The file: this writer's shape, a struct of chunked flat columns.</param>
    /// <param name="policy">What to build; an old entry of another kind or column is kept.</param>
    /// <param name="options">The budget, the key encoder and the block length when the file has no zone map; null for the defaults.</param>
    /// <param name="cancellationToken">Cancels the read and the build; the copy behind the file, once begun, completes.</param>
    /// <exception cref="VortexUnsupportedException">The file's layout is not one this can index.</exception>
    internal static ValueTask<IReadOnlyList<IndexWriteReport>> AppendIndexesAsync(
        string path, WritePolicy policy, VortexWriteOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(policy);
        return AppendCoreAsync(path, policy, options, null, VortexSession.Default, cancellationToken);
    }

    /// <summary>Whether a fragment of <paramref name="file"/> is sealed: the file is, or its session seals what it writes.</summary>
    private static bool SealsFragment(VortexFile file) => file.SealedLayout is not null || file.Session.Seals;

    /// <summary>Why a file's shape keeps it from being indexed after it was written.</summary>
    private static VortexUnsupportedException Refused(string why) =>
        new VortexUnsupportedException(
            "index",
            ComponentKind.Feature,
            $"This file cannot be indexed after it was written: {why}. Write it again with the index in its policy.");

    /// <summary>What the public members build under: the policy's budget and key encoder, and the defaults.</summary>
    private static VortexWriteOptions OptionsOf(IndexPolicy policy) => VortexWriteOptions.Default with { Indexes = policy };

    /// <summary>Refuses a policy naming a column <paramref name="schema"/> does not have, as <c>CreateWriter</c> does.</summary>
    private static void RequireColumns(DType schema, IndexPolicy? declared)
    {
        if (declared is null)
        {
            return;
        }

        foreach (string column in declared.Paths)
        {
            if (!VortexFileWriter.Names(schema, schema.Kind == DTypeKind.Struct, column))
            {
                throw new ArgumentException(
                    $"The index policy names '{column}', which is no column of the file's schema {schema}.", "policy");
            }
        }
    }

    private static ValueTask<IReadOnlyList<IndexWriteReport>> AppendCoreAsync(
        string path, WritePolicy policy, VortexWriteOptions? options, IndexPolicy? declared, VortexSession session,
        CancellationToken cancellationToken) =>
        Execution.HeldLane.StepAsync(session.Lanes, () => AppendOnLaneAsync(path, policy, options, declared, session, cancellationToken), cancellationToken);

    private static async ValueTask<IReadOnlyList<IndexWriteReport>> AppendOnLaneAsync(
        string path, WritePolicy policy, VortexWriteOptions? options, IndexPolicy? declared, VortexSession session,
        CancellationToken cancellationToken)
    {
        string scratch = path + ".indexing-" + Guid.NewGuid().ToString("N");
        IReadOnlyList<IndexWriteReport> reports;
        long length;
        try
        {
            VortexFile file = await session.OpenAsync(path, null, cancellationToken).ConfigureAwait(false);
            await using (file.ConfigureAwait(false))
            {
                VortexFileRepair.ThrowIfTorn(path, file, "An index");
                RequireColumns(file.DType, declared);

                // A sealed file takes the runs and the tail as an epoch of its own, under the data key
                // it names, after its last trailer; a session that seals adds no plaintext to a plain one.
                Sealing.SealedLayout? sealedLayout = file.SealedLayout;
                if (sealedLayout is null && session.Seals)
                {
                    throw VortexFileWriter.RefusedPlainAppend(path, "an index");
                }

                length = sealedLayout?.ObjectLength ?? file.FileLength;

                // The tail is written into the scratch from its start, while its offsets count from
                // the end of the file it goes behind: of its plaintext, for a sealed one. The scratch
                // of a sealed file holds the sealed epoch, so no plaintext reaches it.
                // The pass is a job: the tail's segments, its indexes' and its blobs' blocks count under the session's jobs'
                // budget until it ends.
                using WriterMemory memory = new WriterMemory(file.Session);
                memory.GoesOn();
                MemoryAccount account = memory.Account;
                FilePipeWriter tail = new FilePipeWriter(
                    System.IO.File.OpenHandle(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.Asynchronous),
                    0,
                    new AccountMemoryPool(account));
                ISegmentSink sink = sealedLayout is null
                    ? new PipeSegmentSink(tail, file.FileLength)
                    : new Sealing.SealingSegmentSink(tail, sealedLayout, ct => session.Keys!.UnwrapAsync(sealedLayout.Descriptor, ct)) { Account = account };
                try
                {
                    EncodingDictionary encodings = new EncodingDictionary(ComponentKind.Array, options?.TargetEdition ?? EditionRegistry.Newest);
                    List<string> old = new List<string>(file.ArrayEncodingCount);
                    for (int i = 0; i < file.ArrayEncodingCount; i++)
                    {
                        old.Add(file.GetArrayEncodingId(i));
                    }

                    encodings.Seed(old);
                    IndexDirectory? previous = file.HasIndexDirectory
                        ? await file.ReadIndexDirectoryAsync(cancellationToken).ConfigureAwait(false)
                        : null;
                    using IndexWriter indexes = await BuildAsync(
                        file, sink, policy, options, encodings, previous?.Entries ?? [], file.FileLength,
                        new RowRange(0, file.RowCount), sealedLayout is not null, account, cancellationToken).ConfigureAwait(false);
                    reports = [.. indexes.Reports];
                    await WriteTailAsync(file, sink, indexes, encodings, options?.Identity, cancellationToken).ConfigureAwait(false);
                    await sink.FinishAsync(cancellationToken).ConfigureAwait(false);
                    await sink.FlushAsync(cancellationToken).ConfigureAwait(false);
                    await tail.CompleteAsync().ConfigureAwait(false);
                }
                catch
                {
                    tail.Abandon();
                    throw;
                }
                finally
                {
                    (sink as Sealing.SealingSegmentSink)?.Release();
                }
            }

            // The reader is closed: the tail goes behind the file.
            using SafeFileHandle target = System.IO.File.OpenHandle(
                path, FileMode.Open, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
            if (RandomAccess.GetLength(target) != length)
            {
                throw new IOException($"{path} changed while it was being indexed.");
            }

            // The reader that built the index may have left the file mapped: on Windows a mapping
            // would forbid the truncation a failed copy undoes itself with.
            Vorticity.IO.MappedFileCache.ReleaseEverywhere(target);

            using SafeFileHandle source = System.IO.File.OpenHandle(
                scratch, FileMode.Open, FileAccess.Read, FileShare.None, FileOptions.Asynchronous | FileOptions.SequentialScan);

            // Bytes behind the file all go or none stay: a cancellation here would tear the file, so
            // the copy is not cancellable, and a failure truncates what it wrote.
            try
            {
                await CopyBehindAsync(source, target, length).ConfigureAwait(false);
            }
            catch
            {
                RandomAccess.SetLength(target, length);
                throw;
            }
        }
        finally
        {
            System.IO.File.Delete(scratch);
        }

        return reports;
    }

    /// <summary>Every byte of <paramref name="source"/>, written into <paramref name="target"/> from <paramref name="at"/> on.</summary>
    private static async ValueTask CopyBehindAsync(SafeFileHandle source, SafeFileHandle target, long at)
    {
        const int ChunkBytes = 1 << 20;
        long length = RandomAccess.GetLength(source);
        Buffers.Block<byte> chunk = Buffers.Blocks.Rent<byte>((int)Math.Min(ChunkBytes, Math.Max(length, 1)));
        try
        {
            for (long done = 0; done < length;)
            {
                int wanted = (int)Math.Min(chunk.Length, length - done);
                int read = await RandomAccess.ReadAsync(source, chunk.AsMemory(0, wanted), done).ConfigureAwait(false);
                if (read <= 0)
                {
                    throw new IOException($"The index scratch ended at {done} of its {length} bytes.");
                }

                await RandomAccess.WriteAsync(target, chunk.AsMemory(0, read), at + done).ConfigureAwait(false);
                done += read;
            }
        }
        finally
        {
            Buffers.Blocks.Return(chunk);
        }
    }

    /// <summary>
    /// Indexes the rows <paramref name="rows"/> of <paramref name="file"/> under
    /// <paramref name="policy"/> into a fragment, leaving the file untouched; a reader adds it to
    /// the file's own index with <see cref="VortexOpenOptions.IndexFragments"/>.
    /// </summary>
    /// <param name="file">The file, open. It is read, never written.</param>
    /// <param name="policy">What to build.</param>
    /// <param name="rows">
    /// The rows to index, whole blocks: from a block boundary to a block boundary, or to the file's
    /// end. The whole file is <c>new RowRange(0, file.RowCount)</c>.
    /// </param>
    /// <param name="storeToken">
    /// The store's token for the file, which binds the fragment to a file written without an
    /// identity; null to bind by the identity alone.
    /// </param>
    /// <param name="contentHash">
    /// The XXH3-128 of the file's bytes when the caller knows it, recorded for verification; null to
    /// record none. No reader computes it.
    /// </param>
    /// <param name="options">
    /// As for <see cref="AppendIndexesAsync(string, WritePolicy, VortexWriteOptions?, CancellationToken)"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <remarks>
    /// A fragment over a range covers only the blocks of that range, so a key source refuses the
    /// entry until fragments cover the whole file. A dictionary probe follows the file's chunks
    /// rather than the rows, and is written whole or not at all.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The file has no identity and no store token was given.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The range is empty, past the file, or not whole blocks.</exception>
    /// <exception cref="VortexException">An index the policy marked required was not built.</exception>
    /// <exception cref="VortexUnsupportedException">The file's layout is not one this can index.</exception>
    internal static ValueTask<IndexFragment> BuildFragmentAsync(
        VortexFile file,
        WritePolicy policy,
        RowRange rows,
        string? storeToken = null,
        UInt128? contentHash = null,
        VortexWriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(policy);

        // A dataset's fragments go in its commits, which an encrypted dataset seals whole.
        return FragmentCoreAsync(file, policy, rows, storeToken, contentHash, options, null, seal: false, cancellationToken);
    }

    /// <summary>The fragment, in memory: sealed under the file's session's keys when <paramref name="seal"/> says so.</summary>
    private static ValueTask<IndexFragment> FragmentCoreAsync(
        VortexFile file, WritePolicy policy, RowRange rows, string? storeToken, UInt128? contentHash,
        VortexWriteOptions? options, IndexPolicy? declared, bool seal, CancellationToken cancellationToken) =>
        Execution.HeldLane.StepAsync(
            file.Session.Lanes,
            () => FragmentOnLaneAsync(file, policy, rows, storeToken, contentHash, options, declared, seal, cancellationToken),
            cancellationToken);

    private static async ValueTask<IndexFragment> FragmentOnLaneAsync(
        VortexFile file, WritePolicy policy, RowRange rows, string? storeToken, UInt128? contentHash,
        VortexWriteOptions? options, IndexPolicy? declared, bool seal, CancellationToken cancellationToken)
    {
        VortexFileRepair.ThrowIfTorn("The file", file, "A fragment");
        if (file.StoredIdentity is null && storeToken is null)
        {
            throw new ArgumentException(
                "A fragment is bound to its file by the file's identity, or, for a file written without one, by " +
                "its store's token: this file has no identity, and no token was given. Build the fragment from " +
                "the file's path, which gives one.",
                nameof(file));
        }

        RequireColumns(file.DType, declared);
        MemoryStream bytes = new MemoryStream();
        if (!seal)
        {
            StreamSegmentSink sink = new StreamSegmentSink(bytes);
            await using (sink.ConfigureAwait(false))
            {
                IReadOnlyList<IndexWriteReport> reports = await WriteContainerAsync(
                    file, sink, policy, rows, storeToken, contentHash, options, sealScratch: false, cancellationToken).ConfigureAwait(false);
                return new IndexFragment(bytes.ToArray(), reports);
            }
        }

        // Sealed as a file the session writes is, as it is written: its plaintext is never whole in memory.
        System.IO.Pipelines.PipeWriter pipe = System.IO.Pipelines.PipeWriter.Create(
            bytes, new System.IO.Pipelines.StreamPipeWriterOptions(leaveOpen: true));
        Sealing.SealingSegmentSink sealing = new Sealing.SealingSegmentSink(
            pipe, Sealing.SealParameters.ForFile(), file.Session.Keys!.FileKeyAsync) { Account = MemoryAccount.Kept };
        try
        {
            IReadOnlyList<IndexWriteReport> reports = await WriteContainerAsync(
                file, sealing, policy, rows, storeToken, contentHash, options, sealScratch: true, cancellationToken).ConfigureAwait(false);
            await pipe.CompleteAsync().ConfigureAwait(false);
            return new IndexFragment(bytes.ToArray(), reports);
        }
        finally
        {
            sealing.Release();
        }
    }

    /// <summary>Writes one container: the magic, the runs, the bound directory and the trailer.</summary>
    private static async ValueTask<IReadOnlyList<IndexWriteReport>> WriteContainerAsync(
        VortexFile file, ISegmentSink sink, WritePolicy policy, RowRange rows, string? token, UInt128? hash,
        VortexWriteOptions? options, bool sealScratch, CancellationToken cancellationToken)
    {
        await sink.WriteAsync(IndexContainer.Magic.ToArray(), cancellationToken).ConfigureAwait(false);
        EncodingDictionary encodings = new EncodingDictionary(
            ComponentKind.Array, options?.TargetEdition ?? EditionRegistry.Newest);

        // The container is a job: its indexes' and its blobs' blocks count under the session's jobs' budget until it ends.
        using WriterMemory memory = new WriterMemory(file.Session);
        memory.GoesOn();
        using IndexWriter indexes = await BuildAsync(
            file, sink, policy, options, encodings, [], 0, rows, sealScratch, memory.Account, cancellationToken).ConfigureAwait(false);
        FragmentBinding binding = new FragmentBinding(file.FileLength, file.StoredIdentity, token, hash, [.. encodings.Ids]);
        long offset = sink.Position;
        byte[] directory = indexes.Directory(file.RowCount, binding)!;
        await sink.WriteAsync(directory, cancellationToken).ConfigureAwait(false);
        await sink.WriteAsync(IndexContainer.Trailer(offset, directory.Length), cancellationToken).ConfigureAwait(false);
        await sink.FinishAsync(cancellationToken).ConfigureAwait(false);
        await sink.FlushAsync(cancellationToken).ConfigureAwait(false);
        return [.. indexes.Reports];
    }

    /// <summary>
    /// Feeds the range's rows to the builders and writes their runs. What the builders move to disk is
    /// sealed when <c>sealScratch</c> asks, as for a sealed fragment, and always for a sealed file or a
    /// file in a session that seals.
    /// </summary>
    private static async ValueTask<IndexWriter> BuildAsync(
        VortexFile file, ISegmentSink sink, WritePolicy policy, VortexWriteOptions? options,
        EncodingDictionary encodings, IReadOnlyList<IndexEntry> previous, long previousEof, RowRange range,
        bool sealScratch, MemoryAccount account, CancellationToken cancellationToken)
    {
        DType schema = file.DType;
        if (schema.IsDefault || schema.Kind != DTypeKind.Struct)
        {
            throw Refused("its root is not a struct of columns");
        }

        // Beneath an absent row, each column holds some value of a row that is not there, which an index would answer for.
        if (schema.IsNullable)
        {
            throw new VortexUnsupportedException(
                "index",
                ComponentKind.Feature,
                "This file cannot be indexed: its root is a nullable struct, whose columns hold no index, written with the file or after.");
        }

        // Each column's chunks, reached one by one from the layout that holds them; the first
        // column's give the rows every column's must start at.
        int fields = schema.FieldCount;
        LayoutTree tree = file.LayoutTree;
        (LayoutNode chunks, long zoneLength) = VortexFileWriter.AppendPlan.ColumnNode(tree, 0, Refused, codes: true);
        LayoutNode[] columnNodes = new LayoutNode[fields];
        columnNodes[0] = chunks;
        for (int field = 1; field < fields; field++)
        {
            (columnNodes[field], long length) = VortexFileWriter.AppendPlan.ColumnNode(tree, field, Refused, codes: true);
            if (!VortexFileWriter.AppendPlan.SameChunks(chunks, columnNodes[field])
                || (length != 0 && zoneLength != 0 && length != zoneLength))
            {
                throw Refused("its columns are not chunked alike");
            }

            zoneLength = Math.Max(zoneLength, length);
        }

        int chunkCount = VortexFileWriter.AppendPlan.ChunkCount(chunks);

        int blockRows = zoneLength > 0
            ? checked((int)zoneLength)
            : options?.RowBlockSize ?? VortexWriteOptions.Default.RowBlockSize ?? 0;
        if (blockRows <= 0)
        {
            throw Refused("it has no block length: no zone map, and none given to take one from");
        }

        long rows = file.RowCount;
        for (int c = 1; c < chunkCount; c++)
        {
            long start = VortexFileWriter.AppendPlan.ChunkStart(chunks, c);
            if (start % blockRows != 0)
            {
                throw Refused($"its chunk at row {start} does not start a block of {blockRows}");
            }
        }

        // A range is whole blocks: a run covers blocks, and a block cut in two would be claimed by
        // two fragments or by neither.
        bool whole = range.Start == 0 && range.End == rows;
        if (!whole && (range.IsEmpty || range.End > rows || range.Start % blockRows != 0
            || (range.End % blockRows != 0 && range.End != rows)))
        {
            throw new ArgumentOutOfRangeException(
                "rows",
                $"A fragment indexes whole blocks of {blockRows} rows of a file of {rows}: " +
                $"[{range.Start}, {range.End}) is not.");
        }

        IndexWriter indexes = new IndexWriter(
            account, policy, schema, isTabular: true, fields,
            options?.IndexBudgetPerMille ?? VortexWriteOptions.Default.IndexBudgetPerMille, blockRows, options?.KeyEncoder,
            options?.ScratchDirectory, options?.ScratchMemoryBytes ?? IndexWriter.DefaultScratchMemoryBytes,
            options?.WideRowsAbove ?? uint.MaxValue, sealScratch || file.SealedLayout is not null || file.Session.Seals,
            hashedUnitBytes: options?.HashedUnitBytes ?? 0)
        {
            Fences = options?.Fences ?? FenceShape.Default,
            Spared = options?.BudgetSpares,
        };

        // Every payload blob of the pass is assembled in the same workspace, one after the other.
        using ArrayBlobWriter.Workspace blobs = new ArrayBlobWriter.Workspace { Account = account };
        try
        {
            indexes.Preserve(previous, previousEof);

            // The builders' block numbers start where the range does, so their runs say which blocks
            // of the file they cover whatever part of it this pass reads.
            indexes.Begin(checked((int)(range.Start / blockRows)), range.Start);

            // The columns as the dictionary probe and the first-block rule read them: a summary per
            // block, and the chunks that are dictionaries.
            int blockCount = VortexFileWriter.ChunkBlocks(rows, blockRows);
            ColumnWriter[] columns = new ColumnWriter[fields];
            List<long> chunkRows = [];
            bool[] dict = new bool[fields * chunkCount];
            ArrayNodeArena probe = new ArrayNodeArena();
            List<LayoutNode> probed = new List<LayoutNode>(fields * chunkCount);
            for (int field = 0; field < fields; field++)
            {
                for (int c = 0; c < chunkCount; c++)
                {
                    probed.Add(VortexFileWriter.AppendPlan.Chunk(columnNodes[field], c));
                }
            }

            // Every chunk's tree read in one request, where each was a round trip in turn.
            await file.VisitArrayTreesAsync(
                probed, probe, dict, static (dict, at, tree) => dict[at] = tree.Root.Encoding == ArrayEncodingId.Dict, cancellationToken)
                .ConfigureAwait(false);

            for (int field = 0; field < fields; field++)
            {
                BlockStats[] blocks = new BlockStats[blockCount];
                for (int c = 0; c < chunkCount; c++)
                {
                    long start = VortexFileWriter.AppendPlan.ChunkStart(chunks, c);
                    long end = c + 1 < chunkCount ? VortexFileWriter.AppendPlan.ChunkStart(chunks, c + 1) : rows;
                    byte scheme = dict[(field * chunkCount) + c] ? (byte)(ColumnScheme.Dict + 1) : (byte)0;
                    for (long b = start / blockRows; b < VortexFileWriter.ChunkBlocks(end, blockRows); b++)
                    {
                        long blockEnd = Math.Min((b + 1) * blockRows, rows);
                        blocks[b] = BlockStats.Summary(blockEnd - (b * blockRows), 0, false, null, null, scheme);
                    }
                }

                columns[field] = new ColumnWriter();
                columns[field].Seed(blocks);
            }

            int[] fieldNodes = new int[fields];
            bool[] reads = new bool[fields];
            int filled = 0;
            int block = 0;
            for (int c = 0; c < chunkCount; c++)
            {
                long start = VortexFileWriter.AppendPlan.ChunkStart(chunks, c);
                long end = c + 1 < chunkCount ? VortexFileWriter.AppendPlan.ChunkStart(chunks, c + 1) : rows;

                // Every chunk for the dictionary probe, which describes the file's layout and not
                // the rows a pass reads; only the rows the range names for the builders.
                chunkRows.Add(end - start);
                long from = Math.Max(start, range.Start);
                long to = Math.Min(end, range.End);
                if (from >= to)
                {
                    continue;
                }

                // The columns the builders read and no other: an index on one column of a wide file was most of it a decode of
                // the rest. Asked of each chunk, since a builder `Auto` or its own bounds gave up reads nothing more.
                int read = indexes.Reads(reads);
                if (read == 0)
                {
                    // No row to read, and blocks to close all the same: the rows are counted.
                    fieldNodes.AsSpan().Fill(-1);
                    (filled, block) = Feed(indexes, columns, null!, checked((int)(to - from)), fieldNodes, blockRows, filled, block);
                }
                else
                {
                    ScanBuilder scan = file.ScanBuilder().Rows(new RowRange(from, to)).WithPruning(false).WithIndexes(false);
                    if (read < fields)
                    {
                        int[] projected = new int[read];
                        int next = 0;
                        for (int field = 0; field < fields; field++)
                        {
                            if (reads[field])
                            {
                                projected[next++] = field;
                            }
                        }

                        scan.ProjectFields(projected);
                    }

                    await foreach (RecordBatch batch in scan.ExecuteAsync().WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        // The batch's columns are those read, in the file's order.
                        CanonicalNode root = batch.Arena.GetNode(batch.RootIndex);
                        int next = 0;
                        for (int field = 0; field < fields; field++)
                        {
                            fieldNodes[field] = reads[field] ? root.GetFieldIndex(next++) : -1;
                        }

                        (filled, block) = Feed(indexes, columns, batch.Arena, batch.RowCount, fieldNodes, blockRows, filled, block);
                    }
                }

                if (to == range.End && filled > 0)
                {
                    // The last block of the range, which only the end of the file can cut short.
                    indexes.CloseBlock(columns);
                    filled = 0;
                }

                // `Auto` judges a filter against its column's written bytes: the chunk's segments.
                for (int field = 0; field < fields; field++)
                {
                    LayoutNode flat = VortexFileWriter.AppendPlan.Chunk(columnNodes[field], c);
                    indexes.AddColumnBytes(field, file.SegmentSpecs[(int)flat.Segments[0]].Length);
                }

                int firstBlock = checked((int)(from / blockRows));
                await indexes.CloseChunkAsync(
                    firstBlock, VortexFileWriter.ChunkBlocks(to - from, blockRows), from, to - from, cancellationToken).ConfigureAwait(false);
                indexes.Judge();

                // The budget before the bytes, as on the write path: the file's own data bytes are
                // known here, the indexer reading a file that is already whole.
                if (indexes.TryOpenFlush(file.FileLength + indexes.FileBytes))
                {
                    await FlushAsync(indexes, blobs, sink, encodings, cancellationToken).ConfigureAwait(false);
                }
            }

            await indexes.EndOfDataAsync(cancellationToken).ConfigureAwait(false);
            indexes.Judge();
            indexes.SettleBudget(file.FileLength);
            await FlushAsync(indexes, blobs, sink, encodings, cancellationToken).ConfigureAwait(false);
            indexes.Close(columns, chunkRows, blockRows, file.FileLength);
            if (indexes.MissingRequired() is { } missing)
            {
                throw new VortexException(
                    $"The {missing.Kind} index on '{missing.Column}' is required and was not built: {missing.Reason}. The file is left as it was.");
            }

            await indexes.WriteFencePagesAsync(sink, cancellationToken).ConfigureAwait(false);
            return indexes;
        }
        catch
        {
            indexes.Dispose();
            throw;
        }
    }

    /// <summary>
    /// <paramref name="count"/> rows into the builders, cut at block boundaries; the open block's fill and number after them.
    /// A column no builder reads has -1 for its node, and rows no column of is read no arena.
    /// </summary>
    private static (int Filled, int Block) Feed(
        IndexWriter indexes, ColumnWriter[] columns, CanonicalArena arena, int count, int[] fieldNodes, int blockRows, int filled, int block)
    {
        int offset = 0;
        while (offset < count)
        {
            int take = Math.Min(blockRows - filled, count - offset);
            for (int field = 0; field < fieldNodes.Length; field++)
            {
                indexes.Accumulate(field, arena, fieldNodes[field], offset, take);
            }

            indexes.AccumulateKeys(arena, fieldNodes, offset, take);
            indexes.AccumulateNested(arena, fieldNodes, offset, take);
            offset += take;
            filled += take;
            if (filled == blockRows)
            {
                indexes.CloseBlock(columns);
                filled = 0;
                block++;
            }
        }

        return (filled, block);
    }

    private static async ValueTask FlushAsync(
        IndexWriter indexes, ArrayBlobWriter.Workspace blobs, ISegmentSink sink, EncodingDictionary encodings,
        CancellationToken cancellationToken)
    {
        while (indexes.TryTakePayload(blobs, encodings, out ArrayBlobWriter.BlobLease blob, out PendingPayload? payload))
        {
            using (blob)
            {
                long before = sink.Position;
                long aligned = (before + VortexLimits.MaxAlignment - 1) & ~((long)VortexLimits.MaxAlignment - 1);
                if (aligned > before)
                {
                    await sink.WriteAsync(Padding.AsMemory(0, (int)(aligned - before)), cancellationToken).ConfigureAwait(false);
                }

                await sink.WriteAsync(blob.Memory, cancellationToken).ConfigureAwait(false);
                IndexSegment segment = IndexSegment.Of(aligned, blob.Memory.Span, (byte)VortexLimits.MaxAlignmentExponent);
                indexes.Placed(payload!, segment, sink.Position - before, sink.Position);
            }
        }
    }

    /// <summary>The statistics, directory, dtype, layout, footer, postscript and EOF, after the runs.</summary>
    private static async ValueTask WriteTailAsync(
        VortexFile file, ISegmentSink sink, IndexWriter indexes, EncodingDictionary encodings,
        Guid? identity, CancellationToken cancellationToken)
    {
        OldTail old = await OldTail.ReadAsync(file, cancellationToken).ConfigureAwait(false);

        long statisticsOffset = 0;
        int statisticsLength = 0;
        if (old.Statistics is { } statistics)
        {
            statisticsOffset = sink.Position;
            statisticsLength = statistics.Length;
            await sink.WriteAsync(statistics, cancellationToken).ConfigureAwait(false);
        }

        long directoryOffset = sink.Position;
        byte[]? directory = indexes.Directory(file.RowCount);
        if (directory is not null)
        {
            await sink.WriteAsync(directory, cancellationToken).ConfigureAwait(false);
        }

        long dtypeOffset = sink.Position;
        byte[] dtype = DTypeFlatBuffers.Serialize(file.DType);
        await sink.WriteAsync(dtype, cancellationToken).ConfigureAwait(false);

        long layoutOffset = sink.Position;
        await sink.WriteAsync(old.Layout, cancellationToken).ConfigureAwait(false);

        List<string> layouts = new List<string>(file.LayoutEncodingCount);
        for (int i = 0; i < file.LayoutEncodingCount; i++)
        {
            layouts.Add(file.GetLayoutEncodingId(i));
        }

        long footerOffset = sink.Position;
        byte[] footer = VortexFileWriter.Footer(encodings.Ids, layouts, file.SegmentSpecs);
        await sink.WriteAsync(footer, cancellationToken).ConfigureAwait(false);

        // A new postscript is a new version of the bytes, even though no data byte moved: an index
        // built against the old bytes does not describe it. The caller's metadata goes on with it.
        await VortexFileWriter.WriteEndAsync(
            sink,
            new VortexFileWriter.PostscriptPlacement(
                dtypeOffset, dtype.Length, layoutOffset, old.Layout.Length, footerOffset, footer.Length,
                statisticsOffset, statisticsLength, directoryOffset, directory?.Length ?? 0),
            identity,
            UserMetadata.Ordered(await UserMetadata.ReadAsync(file, cancellationToken).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The layout and statistics bytes of the old postscript, which the new one names again.</summary>
    private sealed class OldTail
    {
        internal required byte[] Layout { get; init; }

        internal byte[]? Statistics { get; init; }

        internal static async ValueTask<OldTail> ReadAsync(VortexFile file, CancellationToken cancellationToken)
        {
            long length = file.FileLength;
            int window = (int)Math.Min(length, VortexFileFormat.MaxPostscriptSize + VortexFileFormat.EofSize);
            (SegmentSpec layout, SegmentSpec? statistics) specs;
            using (SegmentOwner tail = await file.Segments.ReadRangeAsync(length - window, window, 1, cancellationToken).ConfigureAwait(false))
            {
                specs = Specs(tail.Buffer);
            }

            byte[] layoutBytes = await ReadAsync(file, specs.layout, cancellationToken).ConfigureAwait(false);
            byte[]? statisticsBytes = specs.statistics is { } s
                ? await ReadAsync(file, s, cancellationToken).ConfigureAwait(false)
                : null;
            return new OldTail { Layout = layoutBytes, Statistics = statisticsBytes };
        }

        private static async ValueTask<byte[]> ReadAsync(VortexFile file, SegmentSpec spec, CancellationToken cancellationToken)
        {
            using SegmentOwner owner = await file.Segments.ReadRangeAsync((long)spec.Offset, (int)spec.Length, 1, cancellationToken).ConfigureAwait(false);
            return owner.Buffer.Span.ToArray();
        }

        private static (SegmentSpec Layout, SegmentSpec? Statistics) Specs(VortexBuffer tail)
        {
            ReadOnlySpan<byte> bytes = tail.Span;
            int eof = bytes.Length - VortexFileFormat.EofSize;
            int length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes[(eof + VortexFileFormat.EofPostscriptLengthOffset)..]);
            int budget = VortexLimits.MaxFlatBufferTables;
            PostscriptView view = PostscriptView.Root(bytes.Slice(eof - length, length), ref budget);
            if (view.Layout.Compression != CompressionScheme.None
                || (view.HasStatistics && view.Statistics.Compression != CompressionScheme.None))
            {
                throw Refused("its layout or statistics segment is compressed");
            }

            SegmentSpec layout = view.Layout.ToSegmentSpec();
            SegmentSpec? statistics = view.HasStatistics ? view.Statistics.ToSegmentSpec() : null;
            return (layout, statistics);
        }
    }
}
