using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO.Hashing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity;
using Vorticity.IO;
using Vorticity.Scanning;

namespace Vorticity.Dataset;

/// <summary>What to verify.</summary>
internal sealed record VerifyOptions
{
    /// <summary>The version to verify, or null for the latest.</summary>
    public ulong? Version { get; init; }

    /// <summary>
    /// A version already verified: what the two share is not checked again. Null, the default,
    /// verifies everything.
    /// </summary>
    public ulong? Since { get; init; }
}

/// <summary>What a verification checked and found.</summary>
public sealed record DatasetVerification
{
    /// <summary>The version verified.</summary>
    public ulong Version { get; init; }

    /// <summary>The version it was verified against, or 0 for a full verification.</summary>
    public ulong Since { get; init; }

    /// <summary>The tree pages read from the store and checked against their references.</summary>
    public long Pages { get; init; }

    /// <summary>The data objects hashed and opened.</summary>
    public long Objects { get; init; }

    /// <summary>The index fragments read and checked.</summary>
    public long Fragments { get; init; }

    /// <summary>The commit objects read whole and checked against their own checksum.</summary>
    public long Commits { get; init; }

    /// <summary>The objects whose entry records no content hash, as an imported one does not; their length is checked instead.</summary>
    public long Unhashed { get; init; }

    /// <summary>Each thing that does not hold, named.</summary>
    public ImmutableArray<string> Problems { get; init; } = [];

    /// <summary>Whether everything checked holds.</summary>
    public bool Holds => Problems.IsDefaultOrEmpty;
}

/// <summary>
/// Checks a version against everything its references and entries promise, offline. Every page is
/// read from its stored copy and never from the copy a header inlines, so that a torn stored page
/// hiding under a sound inlined twin is found; each problem is reported rather than thrown, so one
/// torn page stops only the walk below it. What waits for the store is asked for side by side, and what each check found
/// reported in the order of what was checked.
/// </summary>
internal static class DatasetVerifier
{
    private const int HashChunk = 1 << 20;

    /// <summary>The objects checked side by side, each read whole: a request waits for the store far more than its hash takes.</summary>
    private const int ObjectsAtOnce = 8;

    /// <summary>The pages, and the lengths of objects, asked for side by side.</summary>
    private const int SmallReadsAtOnce = 32;

    /// <summary>
    /// Verifies one version, whole or against one already verified: what the two share by reference
    /// is not checked again.
    /// </summary>
    /// <exception cref="ObjectNotFoundException">The store holds no dataset, or not that version.</exception>
    public static async ValueTask<DatasetVerification> VerifyAsync(
        IObjectStore store, VerifyOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        options ??= new VerifyOptions();
        ulong version = options.Version ?? await DatasetCommitter.NewestVersionAsync(store, cancellationToken).ConfigureAwait(false);
        if (version == 0)
        {
            throw ObjectNotFoundException.For(CommitKey.Prefix);
        }

        Verification run = new Verification(store, cancellationToken);
        CommitHeader target;
        try
        {
            target = (await CommitObject.OpenAsync(store, CommitKey.For(version), cancellationToken).ConfigureAwait(false)).Header;
        }
        catch (CommitFormatException torn)
        {
            // A header that does not open names no page: that is the whole report.
            return new DatasetVerification
            {
                Version = version,
                Since = options.Since ?? 0,
                Commits = 1,
                Problems = [$"'{CommitKey.For(version)}' does not open: {torn.Message}"],
            };
        }

        run.CheckInlined(target);
        await run.CheckStartsAsync(target).ConfigureAwait(false);
        CommitHeader? since = options.Since is { } older and not 0
            ? (await CommitObject.OpenAsync(store, CommitKey.For(older), cancellationToken).ConfigureAwait(false)).Header
            : null;

        DatasetLevels targetLevels = DatasetLevels.Of(target);
        DatasetLevels sinceLevels = since is null ? DatasetLevels.Empty : DatasetLevels.Of(since);
        int levels = Math.Max(targetLevels.Count, sinceLevels.Count);
        for (int level = 0; level < levels; level++)
        {
            await run.DiffAsync(targetLevels[level], sinceLevels[level]).ConfigureAwait(false);
        }

        await run.CheckEntriesAsync().ConfigureAwait(false);
        await run.CheckNamedAsync(targetLevels.Rollups, "rollup", static leaf =>
        {
            RollupEntry rollup = RollupEntry.FromBytes(leaf.Key.Span, leaf.Value.Span);
            return (rollup.Key, rollup.Bytes);
        }).ConfigureAwait(false);
        await run.CheckNamedAsync(targetLevels.PartitionIndexes, "partition index", static leaf =>
        {
            PartitionIndexEntry index = PartitionIndexEntry.FromBytes(leaf.Key.Span, leaf.Value.Span);
            return (index.ObjectKey, index.Bytes);
        }).ConfigureAwait(false);
        await run.CheckCommitsAsync(version).ConfigureAwait(false);
        return new DatasetVerification
        {
            Version = version,
            Since = options.Since ?? 0,
            Pages = run.Pages,
            Objects = run.Objects,
            Fragments = run.Fragments,
            Commits = run.Commits,
            Unhashed = run.Unhashed,
            Problems = [.. run.Problems],
        };
    }

    private sealed class Verification(IObjectStore store, CancellationToken cancellationToken)
    {
        // No header is ever inlined into it: every page it hands back was read from the store.
        private readonly CommitPageSource _pages = new CommitPageSource(store);
        private readonly HashSet<PageReference> _checked = [];
        private readonly HashSet<UInt128> _vouched = [];
        private readonly List<ObjectEntry> _entries = [];

        // The commit objects whose pages or fragments this verify read: each is checked whole once.
        private readonly SortedSet<ulong> _commits = [];

        internal List<string> Problems { get; } = [];

        internal long Commits => _commits.Count;

        internal long Pages { get; private set; }

        internal long Objects { get; private set; }

        internal long Fragments { get; private set; }

        internal long Unhashed { get; private set; }

        /// <summary>
        /// Checks items <c>[0, count)</c>, <paramref name="atOnce"/> side by side at most, and adds what each found to the
        /// report, in their order.
        /// </summary>
        private async ValueTask EachAsync(int count, int atOnce, Func<int, Found, ValueTask> check)
        {
            Found[] found = new Found[count];
            await Execution.Waits.ForAsync(
                count,
                atOnce,
                (at, token) => check(at, found[at] = new Found(token)),
                cancellationToken).ConfigureAwait(false);
            foreach (Found one in found)
            {
                Problems.AddRange(one.Problems);
                _commits.UnionWith(one.Commits);
                Fragments += one.Fragments;
                Unhashed += one.Unhashed;
            }
        }

        internal void CheckInlined(CommitHeader header)
        {
            foreach (CommitLevel level in header.Levels)
            {
                foreach (InlinedPage page in level.Inlined)
                {
                    if (XxHash128.HashToUInt128(page.Bytes.Span) != page.Reference.Hash)
                    {
                        Problems.Add(Invariant($"the header inlines a page of version {page.Reference.Version} at {page.Reference.Offset} whose bytes do not hash to its reference"));
                    }
                }
            }
        }

        /// <summary>
        /// Every place the header says an earlier version's pages start, against that version's own
        /// preamble: a reader reads the pages there without asking, and a wrong one would make every
        /// such page unreadable through this version while each verified whole.
        /// </summary>
        internal ValueTask CheckStartsAsync(CommitHeader header)
        {
            PagesStart[] starts = [.. header.Starts];
            return EachAsync(starts.Length, SmallReadsAtOnce, async (at, found) =>
            {
                PagesStart start = starts[at];
                long actual;
                try
                {
                    actual = await CommitObject.PagesStartAsync(store, CommitKey.For(start.Version), found.Token).ConfigureAwait(false);
                }
                catch (Exception unreadable) when (unreadable is CommitFormatException or ObjectNotFoundException)
                {
                    found.Problems.Add(Invariant($"the header says where version {start.Version}'s pages start, and that version does not say: {unreadable.Message}"));
                    return;
                }

                if (actual != start.Offset)
                {
                    found.Problems.Add(Invariant($"the header says version {start.Version}'s pages start at {start.Offset}, and they start at {actual}"));
                }
            });
        }

        /// <summary>
        /// One level's tree against the same level of the older version, height by height: only the
        /// pages the target holds and the older does not are checked and walked further.
        /// </summary>
        internal async ValueTask DiffAsync(DatasetTree target, DatasetTree since)
        {
            HashSet<PageReference> ours = [];
            HashSet<PageReference> theirs = [];
            int height = Math.Max(target.Depth, since.Depth);
            for (; height >= 1; height--)
            {
                if (height == target.Depth)
                {
                    ours.Add(target.Root);
                }

                if (height == since.Depth)
                {
                    theirs.Add(since.Root);
                }

                HashSet<PageReference> nextOurs = [];
                HashSet<PageReference> nextTheirs = [];
                foreach (ReadOnlyMemory<byte> page in await ReadAsync([.. ours.Where(reference => !theirs.Contains(reference) && _checked.Add(reference))], height).ConfigureAwait(false))
                {
                    if (!page.IsEmpty)
                    {
                        Expand(page, height, nextOurs, _entries, null);
                    }
                }

                // The older version was verified before: its pages are read only to learn which
                // entries it vouched for, and one that fails to read vouches for nothing.
                PageReference[] vouching = [.. theirs.Where(reference => !ours.Contains(reference))];
                ReadOnlyMemory<byte>[] older = new ReadOnlyMemory<byte>[vouching.Length];
                await Execution.Waits.ForAsync(
                    older.Length,
                    SmallReadsAtOnce,
                    async (at, token) =>
                    {
                        try
                        {
                            older[at] = await _pages.ReadPageAsync(vouching[at], token).ConfigureAwait(false);
                        }
                        catch (Exception unreadable) when (unreadable is TornCommitException or ObjectNotFoundException)
                        {
                            older[at] = default;
                        }
                    },
                    cancellationToken).ConfigureAwait(false);
                foreach (ReadOnlyMemory<byte> page in older)
                {
                    if (!page.IsEmpty)
                    {
                        Expand(page, height, nextTheirs, null, _vouched);
                    }
                }

                ours = nextOurs;
                theirs = nextTheirs;
            }
        }

        private static void Expand(
            ReadOnlyMemory<byte> page, int height, HashSet<PageReference> children, List<ObjectEntry>? entries, HashSet<UInt128>? vouched)
        {
            if (height > 1)
            {
                foreach (InternalEntry child in TreePage.ReadInternal(page))
                {
                    children.Add(child.Child);
                }

                return;
            }

            foreach (TreeEntry leaf in TreePage.ReadLeaf(page))
            {
                if (vouched is not null)
                {
                    vouched.Add(XxHash128.HashToUInt128(leaf.Value.Span));
                }
                else
                {
                    entries!.Add(ObjectEntry.FromBytes(leaf.Value));
                }
            }
        }

        /// <summary>The pages <paramref name="references"/> name, in their order, read side by side; one that does not hold is empty, and a problem.</summary>
        private async ValueTask<ReadOnlyMemory<byte>[]> ReadAsync(PageReference[] references, int height)
        {
            ReadOnlyMemory<byte>[] pages = new ReadOnlyMemory<byte>[references.Length];
            await EachAsync(references.Length, SmallReadsAtOnce, async (at, found) =>
            {
                PageReference reference = references[at];
                found.Commits.Add(reference.Version);
                try
                {
                    ReadOnlyMemory<byte> page = await _pages.ReadPageAsync(reference, found.Token).ConfigureAwait(false);
                    if (height > 1 ? TreePage.KindOf(page.Span) != TreePageKind.Internal : TreePage.KindOf(page.Span) != TreePageKind.Leaf)
                    {
                        found.Problems.Add(Invariant($"the page of version {reference.Version} at {reference.Offset} is not the kind its height needs"));
                        return;
                    }

                    pages[at] = page;
                }
                catch (Exception unreadable) when (unreadable is TornCommitException or ObjectNotFoundException or ArgumentOutOfRangeException)
                {
                    found.Problems.Add(Invariant($"the page of version {reference.Version} at {reference.Offset}+{reference.Length}: {(unreadable is TornCommitException { InnerException: { } cause } ? cause : unreadable).Message}"));
                }
            }).ConfigureAwait(false);
            Pages += pages.Count(static page => !page.IsEmpty);
            return pages;
        }

        /// <summary>
        /// The tree of rollups or of partition indexes, every page of it, and the object each entry names: in the store, of the
        /// length its entry says. Their regions are checksummed, which their readers check as they read them.
        /// </summary>
        /// <param name="tree">The tree.</param>
        /// <param name="kind">What its entries name, for a problem to say.</param>
        /// <param name="named">The object an entry of a leaf names, and the length it says.</param>
        internal async ValueTask CheckNamedAsync(DatasetTree tree, string kind, Func<TreeEntry, (string Key, long Bytes)> named)
        {
            if (tree.IsEmpty)
            {
                return;
            }

            PageReference[] references = [tree.Root];
            for (int height = tree.Depth; height >= 1; height--)
            {
                List<PageReference> below = [];
                foreach (ReadOnlyMemory<byte> page in await ReadAsync([.. references.Where(_checked.Add)], height).ConfigureAwait(false))
                {
                    if (page.IsEmpty)
                    {
                        continue;
                    }

                    if (height > 1)
                    {
                        below.AddRange(TreePage.ReadInternal(page).Select(static child => child.Child));
                        continue;
                    }

                    (string Key, long Bytes)[] objects = [.. TreePage.ReadLeaf(page).Select(named)];
                    Objects += objects.Length;
                    await EachAsync(objects.Length, SmallReadsAtOnce, async (at, found) =>
                    {
                        (string key, long bytes) = objects[at];
                        ObjectHead? head = await store.HeadAsync(key, found.Token).ConfigureAwait(false);
                        if (head is not { } held)
                        {
                            found.Problems.Add($"the {kind} '{key}' is not in the store");
                        }
                        else if (held.Length != bytes)
                        {
                            found.Problems.Add(Invariant($"the {kind} '{key}' holds {held.Length} bytes, and its entry says {bytes}"));
                        }
                    }).ConfigureAwait(false);
                }

                references = [.. below];
            }
        }

        internal ValueTask CheckEntriesAsync()
        {
            ObjectEntry[] entries = [.. _entries.Where(entry => !_vouched.Contains(XxHash128.HashToUInt128(entry.ToBytes())))];
            Objects += entries.Length;
            return EachAsync(entries.Length, ObjectsAtOnce, (at, found) => CheckObjectAsync(entries[at], found));
        }

        private async ValueTask CheckObjectAsync(ObjectEntry entry, Found found)
        {
            ObjectHead? head = await store.HeadAsync(entry.Key, found.Token).ConfigureAwait(false);
            if (head is not { } held)
            {
                found.Problems.Add($"'{entry.Key}' is not in the store");
                return;
            }

            if (held.Length != entry.Bytes)
            {
                found.Problems.Add(Invariant($"'{entry.Key}' is {held.Length} bytes and its entry says {entry.Bytes}"));
                return;
            }

            // A sealed object's envelope first: its frames all authenticate as its plaintext is hashed,
            // and its two descriptors are the same bytes.
            if (store is SealedObjectStore { Seals: true } sealedStore
                && await sealedStore.CheckEnvelopeAsync(entry.Key, found.Token).ConfigureAwait(false) is { } envelope)
            {
                found.Problems.Add(envelope);
                return;
            }

            if (entry.Hash == UInt128.Zero)
            {
                found.Unhashed++;
            }
            else if (await HashAsync(entry, held.Length, found).ConfigureAwait(false) is { } hash && hash != entry.Hash)
            {
                found.Problems.Add(Invariant($"'{entry.Key}' hashes to {hash:x32} and its entry says {entry.Hash:x32}"));
            }

            List<ReadOnlyMemory<byte>> fragments = [];
            foreach (PageReference reference in entry.Fragments)
            {
                found.Fragments++;
                found.Commits.Add(reference.Version);
                try
                {
                    fragments.AddRange(FragmentBundle.Unpack(
                        await _pages.ReadFragmentAsync(reference, found.Token).ConfigureAwait(false)));
                }
                catch (Exception unreadable) when (unreadable is CommitFormatException or ObjectNotFoundException or ArgumentOutOfRangeException)
                {
                    found.Problems.Add(Invariant($"'{entry.Key}': the fragment in version {reference.Version} at {reference.Offset}+{reference.Length}: {unreadable.Message}"));
                }
            }

            await CheckFileAsync(entry, fragments, found).ConfigureAwait(false);
        }

        /// <summary>
        /// Checks the counts of an entry's deleted rows (<see cref="DeletedCounts"/>) against the rows its vector names, read
        /// from the file and counted again: a question subtracts them from the object's own counts, and counts of other
        /// rows would answer it wrongly where its rows answer it rightly.
        /// </summary>
        private async ValueTask CheckNegativesAsync(ObjectEntry entry, VortexFile file, Found found)
        {
            found.Commits.Add(entry.NegativesAt.Version);
            DeletedCounts stored;
            DeletionVector deletions;
            try
            {
                stored = (await entry.NegativesAsync(_pages, found.Token).ConfigureAwait(false))!;
                deletions = entry.Deletions;
            }
            catch (CommitFormatException malformed)
            {
                found.Problems.Add($"'{entry.Key}': its counts of deleted rows are not counts of them: {malformed.Message}");
                return;
            }
            catch (InvalidOperationException)
            {
                // The vector did not resolve, which is reported already.
                return;
            }
            catch (Exception unreadable) when (unreadable is TornCommitException or ObjectNotFoundException or ArgumentOutOfRangeException)
            {
                found.Problems.Add(Invariant($"'{entry.Key}': its counts of deleted rows in version {entry.NegativesAt.Version} at {entry.NegativesAt.Offset}+{entry.NegativesAt.Length}: {(unreadable is TornCommitException { InnerException: { } cause } ? cause : unreadable).Message}"));
                return;
            }

            DeletedCounts.Builder counted = new DeletedCounts.Builder(file.DType, stored.Columns);
            await foreach (RecordBatch batch in file.ScanBuilder().WithCompaction(false).WithEncodings(false).Take(deletions.Rows()).ExecuteAsync()
                .WithCancellation(found.Token).ConfigureAwait(false))
            {
                counted.Add(batch);
            }

            if (stored.Differs(counted.Finish()) is { } difference)
            {
                found.Problems.Add($"'{entry.Key}': its counts of deleted rows are not those of the rows it deletes: {difference}");
            }
        }

        private async ValueTask CheckFileAsync(ObjectEntry entry, List<ReadOnlyMemory<byte>> fragments, Found found)
        {
            VortexOpenOptions options = ObjectCache.OpenOptionsOf(entry, fragments);
            ISegmentReader source;
            try
            {
                source = await SealedObjectStore.OpenDataAsync(store, entry.Key, entry.Uid, entry.Bytes, found.Token).ConfigureAwait(false);
            }
            catch (Exception unreadable) when (unreadable is VortexFormatException or VortexEncryptionException)
            {
                found.Problems.Add($"'{entry.Key}' does not open: {unreadable.Message}");
                return;
            }

            await using (source.ConfigureAwait(false))
            {
                VortexFile file;
                try
                {
                    file = await VortexFile.OpenAsync(source, options, found.Token).ConfigureAwait(false);
                }
                catch (Exception unreadable) when (unreadable is VortexFormatException or VortexEncryptionException)
                {
                    found.Problems.Add($"'{entry.Key}' does not open: {unreadable.Message}");
                    return;
                }

                await using (file.ConfigureAwait(false))
                {
                    // The file holds its deleted rows too, which the entry counts apart.
                    if (file.RowCount != entry.PhysicalRows)
                    {
                        found.Problems.Add(entry.HasDeletions
                            ? Invariant($"'{entry.Key}' holds {file.RowCount} rows and its entry says {entry.Rows} and {entry.DeletedRows} deleted")
                            : Invariant($"'{entry.Key}' holds {file.RowCount} rows and its entry says {entry.Rows}"));
                    }

                    // A read decodes the vector when it opens the object; verify decodes every one,
                    // reading one out of line from the commit object it lies in, checked by its hash.
                    if (entry.HasDeletions)
                    {
                        if (entry.VectorAt.Exists)
                        {
                            found.Commits.Add(entry.VectorAt.Version);
                        }

                        try
                        {
                            await entry.ResolveAsync(_pages, found.Token).ConfigureAwait(false);
                            _ = entry.Deletions;
                        }
                        catch (CommitFormatException malformed)
                        {
                            found.Problems.Add($"'{entry.Key}': its deleted rows are not a vector of its own rows: {malformed.Message}");
                        }
                        catch (Exception unreadable) when (unreadable is TornCommitException or ObjectNotFoundException or ArgumentOutOfRangeException)
                        {
                            found.Problems.Add(Invariant($"'{entry.Key}': its vector in version {entry.VectorAt.Version} at {entry.VectorAt.Offset}+{entry.VectorAt.Length}: {(unreadable is TornCommitException { InnerException: { } cause } ? cause : unreadable).Message}"));
                        }

                        if (entry.HasNegatives)
                        {
                            await CheckNegativesAsync(entry, file, found).ConfigureAwait(false);
                        }
                    }

                    if (entry.Uid != UInt128.Zero && VortexDataset.Identity(file) != entry.Uid)
                    {
                        found.Problems.Add($"'{entry.Key}' is not the object its entry names: another identity");
                    }

                    VortexIndexVerification indexes = await file.VerifyIndexesAsync(found.Token).ConfigureAwait(false);
                    foreach (string torn in indexes.Torn)
                    {
                        found.Problems.Add($"'{entry.Key}': the index region {torn} does not hold its checksum");
                    }

                    if (indexes.FileHashHolds == false)
                    {
                        found.Problems.Add($"'{entry.Key}': the bytes are not the ones a fragment was built over");
                    }

                    for (int i = 0; i < file.IndexFragmentRefusals.Count; i++)
                    {
                        if (file.IndexFragmentRefusals[i] is { } refusal)
                        {
                            found.Problems.Add(Invariant($"'{entry.Key}': fragment {i} is refused: {refusal}"));
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Checks every commit object this verify read from whole, including the checksum a reader
        /// only covers when its one open read happens to span the whole object.
        /// </summary>
        internal ValueTask CheckCommitsAsync(ulong version)
        {
            _commits.Add(version);
            ulong[] commits = [.. _commits];
            return EachAsync(commits.Length, ObjectsAtOnce, async (at, found) =>
            {
                string key = CommitKey.For(commits[at]);
                if (await store.HeadAsync(key, found.Token).ConfigureAwait(false) is not { } head)
                {
                    found.Problems.Add($"'{key}' is not in the store");
                    return;
                }

                // A sealed commit is read whole as plaintext, every frame authenticated on the way,
                // and its two descriptors are compared.
                long length = head.Length;
                try
                {
                    if (store is SealedObjectStore { Seals: true } sealedStore)
                    {
                        if (await sealedStore.CheckEnvelopeAsync(key, found.Token).ConfigureAwait(false) is { } envelope)
                        {
                            found.Problems.Add(envelope);
                            return;
                        }

                        length = await sealedStore.CommitLengthAsync(key, found.Token).ConfigureAwait(false);
                    }

                    // Copied once into its bytes, one request a store that streams answers, where a read of a mebibyte at a
                    // time was a request each.
                    byte[] bytes = new byte[length];
                    using (System.IO.MemoryStream into = new System.IO.MemoryStream(bytes, writable: true))
                    {
                        await store.CopyToAsync(key, 0, length, into, null, found.Token).ConfigureAwait(false);
                    }

                    CommitObject.Open(bytes, bytes.Length);
                }
                catch (Exception torn) when (torn is CommitFormatException or VortexEncryptionException or VortexFormatException)
                {
                    found.Problems.Add($"'{key}': {torn.Message}");
                }
            });
        }

        /// <summary>
        /// The XXH3-128 of an object's content: its bytes, or a sealed object's plaintext, every
        /// frame decrypted and checked on the way. Null, with the problem recorded, when it cannot be read.
        /// </summary>
        private async ValueTask<UInt128?> HashAsync(ObjectEntry entry, long length, Found found)
        {
            XxHash128 hash = new XxHash128();
            if (store is not SealedObjectStore { Seals: true })
            {
                // Copied once through the hash, a short object hashing to what its entry does not name.
                using HashingStream hashing = new HashingStream(hash);
                await store.CopyToAsync(entry.Key, 0, length, hashing, null, found.Token).ConfigureAwait(false);
                return hash.GetCurrentHashAsUInt128();
            }

            try
            {
                ISegmentReader plain = await SealedObjectStore.OpenDataAsync(store, entry.Key, entry.Uid, entry.Bytes, found.Token).ConfigureAwait(false);
                await using (plain.ConfigureAwait(false))
                {
                    long plainLength = await plain.GetLengthAsync(found.Token).ConfigureAwait(false);
                    for (long at = 0; at < plainLength; at += HashChunk)
                    {
                        Buffers.SegmentOwner chunk = await plain
                            .ReadRangeAsync(at, (int)Math.Min(HashChunk, plainLength - at), 1, found.Token).ConfigureAwait(false);
                        try
                        {
                            hash.Append(chunk.Buffer.Span);
                        }
                        finally
                        {
                            chunk.Release();
                        }
                    }
                }

                return hash.GetCurrentHashAsUInt128();
            }
            catch (Exception unreadable) when (unreadable is VortexFormatException or VortexEncryptionException)
            {
                found.Problems.Add($"'{entry.Key}' does not decrypt: {unreadable.Message}");
                return null;
            }
        }

        private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

        /// <summary>What the check of one page, object or commit found, apart from those checked beside it, and the token its reads take.</summary>
        private sealed class Found(CancellationToken token)
        {
            internal CancellationToken Token { get; } = token;

            internal List<string> Problems { get; } = [];

            /// <summary>The commit objects whose pages or fragments it read.</summary>
            internal List<ulong> Commits { get; } = [];

            internal long Fragments { get; set; }

            internal long Unhashed { get; set; }
        }
    }
}
