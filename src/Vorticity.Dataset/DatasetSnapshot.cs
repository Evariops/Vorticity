using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.IO;
using Vorticity.Scanning;

namespace Vorticity.Dataset;

/// <summary>
/// One version of a dataset as a reader holds it: its header, its levels, and where their pages are
/// read from. Immutable, so a scan built over it reads that version whatever its handle does next.
/// </summary>
internal sealed class DatasetSnapshot
{
    private readonly ObjectCache _objects;
    private long _knownAt;

    // Per level, the root of its tree as the key walks of the version parsed it.
    private ParsedPage?[]? _roots;

    internal DatasetSnapshot(
        CommitObject commit, CommitPageSource pages, ObjectCache objects, DateTimeOffset knownAt, PathCosts costs, DatasetSnapshot? previous = null)
    {
        Costs = costs;
        Commit = commit;
        Header = commit.Header;
        Levels = DatasetLevels.Of(Header);
        Pages = pages;
        Schema = DatasetSchema.Of(Header, previous?.Schema);

        // What the version before decoded of a tree this one did not change: an append changes neither its rollups nor its
        // partitions' indexes.
        if (previous is not null && previous.Levels.Rollups.Root == Levels.Rollups.Root)
        {
            _rollups = Volatile.Read(ref previous._rollups);
        }

        if (previous is not null && previous.Levels.PartitionIndexes.Root == Levels.PartitionIndexes.Root)
        {
            _partitionIndexes = Volatile.Read(ref previous._partitionIndexes);
        }

        _objects = objects;
        _knownAt = knownAt.UtcTicks;
    }

    /// <summary>What a path costs an object of the version, at the dataset's cost profile.</summary>
    internal PathCosts Costs { get; }

    /// <summary>The version's commit object, as the handle read it or wrote it.</summary>
    internal CommitObject Commit { get; }

    /// <summary>The version's header.</summary>
    internal CommitHeader Header { get; }

    /// <summary>
    /// The last time the handle knew this version to be the latest, by its own clock. A version after
    /// it was created later, and vacuum takes a commit only a retention window after the next one
    /// superseded it: until then every version after this one is still in the store.
    /// </summary>
    internal DateTimeOffset KnownAt => new DateTimeOffset(Atomic.Read(ref _knownAt), TimeSpan.Zero);

    /// <summary>The version's schema, which every object it holds reads as.</summary>
    internal DatasetSchema Schema { get; }

    /// <summary>The version.</summary>
    internal ulong Version => Header.Version;

    /// <summary>Counts a read of this version under way with the handle's open objects (<see cref="ObjectCache.BeginRead"/>).</summary>
    internal void BeginRead() => _objects.BeginRead(Version);

    /// <summary>Counts the end of a read <see cref="BeginRead"/> counted.</summary>
    internal void EndRead() => _objects.EndRead(Version);

    /// <summary>Its levels, where level 0 is the one an append lands in.</summary>
    internal DatasetLevels Levels { get; }

    /// <summary>Where its tree pages are read from.</summary>
    internal CommitPageSource Pages { get; }

    /// <summary>The objects a walk of it opens side by side, the most (<see cref="ObjectCache.ReadsAtOnce"/>).</summary>
    internal int ReadsAtOnce => _objects.ReadsAtOnce;

    /// <summary>The rows of every object it holds.</summary>
    internal long RowCount => Levels.Rows;

    /// <summary>Records that the handle found, at <paramref name="at"/>, that this version was still the latest.</summary>
    internal void Confirm(DateTimeOffset at)
    {
        long ticks = at.UtcTicks;
        long seen = Atomic.Read(ref _knownAt);
        while (ticks > seen)
        {
            long found = Atomic.CompareExchange(ref _knownAt, ticks, seen);
            if (found == seen)
            {
                return;
            }

            seen = found;
        }
    }

    /// <summary>
    /// The objects inside <c>[from, to)</c> whose summaries, and their ancestors', do not refute
    /// the pruner, in key order. A null pruner keeps every object. A subtree of a level that
    /// <paramref name="covered"/> says another answer takes whole, rollups', is passed over as a refuted one is, and an object
    /// that holds none of the rows <paramref name="taken"/>, ascending, when it is given, is neither parsed nor counted: over
    /// one level, no page that holds none of them is read.
    /// </summary>
    /// <remarks>
    /// A single level takes its own walk, which places a subtree ruled out by its parent's row sum without reading it.
    /// Across levels a row's place depends on the entries of every level below it in key order, those of a subtree ruled
    /// out included: each level is walked with the subtrees it rules out standing as single steps, whose rows are counted
    /// whole when no step of another level falls inside their key span, and which are read after all when one does, since
    /// their rows then interleave with that level's. Only the parts of a level that interleave with another are read for
    /// nothing.
    /// </remarks>
    internal async IAsyncEnumerable<PositionedObject> WalkAsync(
        SummaryPruner? pruner,
        long from,
        long to,
        DatasetScanCounters? metrics,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Func<int, InternalEntry, bool>? covered = null,
        ReadOnlyMemory<long>? taken = null)
    {
        // Each node and each entry is asked about the pruner's columns alone, decoded out of its summaries in place into
        // one buffer the walk keeps; an entry is parsed whole only once it is kept, and then once a page for as long as
        // the page lives. A leaf page's entries are read where they lie, here, so that an object costs one step of this
        // enumerator and no other.
        SummaryReader? reader = pruner is null ? null : new SummaryReader(pruner.Paths);
        Func<InternalEntry, bool>? mayMatch = pruner is null ? null : node =>
            node.Summary.IsEmpty || pruner.MayMatch(reader!.OfNode(node.Summary), node.Rows);

        List<DatasetTree> trees = [];
        List<int> levels = [];
        foreach ((int occupied, DatasetTree tree) in Levels.Occupied())
        {
            trees.Add(tree);
            levels.Add(occupied);
        }

        if (trees.Count <= 1)
        {
            DatasetTree only = trees.Count == 1 ? trees[0] : DatasetTree.Empty;
            int level = trees.Count == 1 ? levels[0] : 0;
            Func<InternalEntry, bool>? kept = Kept(mayMatch, covered, level);
            Func<InternalEntry, bool>? descend = kept is null ? null : node =>
            {
                if (kept(node))
                {
                    return true;
                }

                if (metrics is { } counters)
                {
                    lock (counters)
                    {
                        counters.SubtreesSkipped++;
                    }
                }

                return false;
            };

            await foreach (PositionedLeaf leaf in only.WalkLeavesHoldingAsync(Pages, from, to, taken, descend, cancellationToken).ConfigureAwait(false))
            {
                TreePage.LeafReader entries = new TreePage.LeafReader(leaf.Page);
                ObjectEntry?[]? slots = _objects.Entries.SlotsOf(leaf.Page, entries.Count);
                long row = leaf.FirstRow;
                for (int index = 0; entries.TryRead(out TreeEntry held); index++)
                {
                    long first = row;
                    row += held.Rows;
                    if (first < to && row > from && (taken is not { } rows || DatasetTree.HoldsOne(rows.Span, first, row)) && Keeps(held, pruner, reader, metrics))
                    {
                        yield return new PositionedObject(EntryMemo.Of(slots, index, held.Value), first) { Level = level, TreeKey = held.Key };
                    }
                }
            }

            yield break;
        }

        await ReadTopsAsync(trees, cancellationToken).ConfigureAwait(false);
        TreeWalk[] walks = new TreeWalk[trees.Count];
        bool[] live = new bool[trees.Count];
        try
        {
            for (int i = 0; i < trees.Count; i++)
            {
                walks[i] = new TreeWalk(trees[i], Pages, Kept(mayMatch, covered, levels[i]), cancellationToken, _objects.Entries);
                live[i] = await walks[i].MoveNextAsync().ConfigureAwait(false);
            }

            long row = 0;
            while (row < to)
            {
                // Ties go to the lower level, which is the order the merge gives every key.
                int smallest = -1;
                for (int i = 0; i < walks.Length; i++)
                {
                    if (live[i] && (smallest < 0 || TreePage.Compare(walks[i].Key, walks[smallest].Key) < 0))
                    {
                        smallest = i;
                    }
                }

                if (smallest < 0)
                {
                    yield break;
                }

                TreeWalk walk = walks[smallest];
                if (walk.IsRuledOut)
                {
                    if (Interleaves(walks, live, smallest))
                    {
                        walk.Expand();
                        live[smallest] = await walk.MoveNextAsync().ConfigureAwait(false);
                        continue;
                    }

                    if (metrics is { } counters)
                    {
                        lock (counters)
                        {
                            counters.SubtreesSkipped++;
                        }
                    }
                }
                else if (row + walk.Entry.Rows > from && (taken is not { } rows || DatasetTree.HoldsOne(rows.Span, row, row + walk.Entry.Rows))
                    && Keeps(walk.Entry, pruner, reader, metrics))
                {
                    yield return new PositionedObject(walk.Object, row) { Level = levels[smallest], TreeKey = walk.Entry.Key };
                }

                row += walk.Rows;
                live[smallest] = await walk.MoveNextAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (TreeWalk? walk in walks)
            {
                if (walk is not null)
                {
                    await walk.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// The objects of every level that <paramref name="settled"/> says no answer of, one level after the other, for a question
    /// their places in the version do not matter to: it is told the summary of a page's objects before the page is read, and
    /// passes over the page, then that of an object before its entry is parsed. An object's rows are placed in its level's.
    /// </summary>
    /// <param name="settled">Whether summaries answer for the rows they cover: a page's, out of its parent, or an object's.</param>
    /// <param name="metrics">Where the objects considered and the pages passed over are counted.</param>
    /// <param name="cancellationToken">Cancels the reads of the trees' pages.</param>
    internal async IAsyncEnumerable<PositionedObject> WalkLevelsAsync(
        Func<ReadOnlyMemory<byte>, bool, bool> settled, DatasetScanCounters? metrics, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        List<(int Level, DatasetTree Tree)> levels = [.. Levels.Occupied()];
        await ReadTopsAsync(levels.ConvertAll(static level => level.Tree), cancellationToken).ConfigureAwait(false);
        bool Descends(InternalEntry node)
        {
            if (!settled(node.Summary, true))
            {
                return true;
            }

            if (metrics is { } counters)
            {
                lock (counters)
                {
                    counters.SubtreesSkipped++;
                }
            }

            return false;
        }

        foreach ((int level, DatasetTree tree) in levels)
        {
            await foreach (PositionedLeaf leaf in tree.WalkLeavesAsync(Pages, 0, long.MaxValue, Descends, cancellationToken).ConfigureAwait(false))
            {
                TreePage.LeafReader entries = new TreePage.LeafReader(leaf.Page);
                ObjectEntry?[]? slots = _objects.Entries.SlotsOf(leaf.Page, entries.Count);
                long row = leaf.FirstRow;
                for (int index = 0; entries.TryRead(out TreeEntry held); index++)
                {
                    if (Keeps(held, null, null, metrics) && held.Rows > 0 && !settled(ObjectEntry.SummaryOf(held.Value), false))
                    {
                        yield return new PositionedObject(EntryMemo.Of(slots, index, held.Value), row) { Level = level, TreeKey = held.Key };
                    }

                    row += held.Rows;
                }
            }
        }
    }

    /// <summary>
    /// The tops of the levels the handle does not hold yet, read side by side before the walks start. A header carries
    /// none of the pages an earlier version wrote, so each level the version's commit did not change would otherwise cost
    /// a cold walk a round trip of its own, one after the other; every walk reads its top first, so none is read for
    /// nothing. A handle that holds them reads nothing and allocates nothing here.
    /// </summary>
    private ValueTask ReadTopsAsync(List<DatasetTree> trees, CancellationToken cancellationToken)
    {
        // The roots not in hand, all read side by side: each read leaves its page in hand for the walk, and the first
        // failure calls the others off.
        List<PageReference>? unread = null;
        foreach (DatasetTree tree in trees)
        {
            if (!Pages.TryGetInHand(tree.Root, out _))
            {
                (unread ??= new List<PageReference>(trees.Count)).Add(tree.Root);
            }
        }

        return unread is null
            ? default
            : Execution.Waits.ForAsync(unread.Count, unread.Count, async (root, token) => await Pages.ReadPageAsync(unread[root], token).ConfigureAwait(false), cancellationToken);
    }

    /// <summary>
    /// Whether a walk keeps an entry inside its rows: one the pruner's columns in its summaries, read where they lie, do
    /// not refute. Counted, considered and skipped.
    /// </summary>
    private static bool Keeps(in TreeEntry held, SummaryPruner? pruner, SummaryReader? reader, DatasetScanCounters? metrics)
    {
        if (metrics is { } counters)
        {
            lock (counters)
            {
                counters.ObjectsConsidered++;
            }
        }

        if (pruner is null || pruner.MayMatch(reader!.Of(ObjectEntry.SummaryOf(held.Value)), held.Rows))
        {
            return true;
        }

        if (metrics is { } skipped)
        {
            lock (skipped)
            {
                skipped.ObjectsSkipped++;
            }
        }

        return false;
    }

    /// <summary>The index of <paramref name="partition"/> the version holds (D13), or null for none.</summary>
    /// <param name="partition">The partition's value, row-encoded as it leads its objects' tree keys; empty for a dataset without one.</param>
    /// <param name="cancellationToken">Cancels the reads of the tree.</param>
    internal async ValueTask<PartitionIndexEntry?> PartitionIndexAsync(ReadOnlyMemory<byte> partition, CancellationToken cancellationToken)
    {
        if (Levels.PartitionIndexes.IsEmpty)
        {
            return null;
        }

        // Found once a version, above a floor the registry of kept memory leaves: each asking decoded the entry again, its
        // object's key and every uid it covers, ten kilobytes a lookup over a month's days. A partition given in an array
        // of its own is kept under it.
        ClockMemo<byte[], PartitionIndexEntry?> found = Volatile.Read(ref _partitionIndexes)
            ?? Interlocked.CompareExchange(ref _partitionIndexes, ClockMemo<byte[], PartitionIndexEntry?>.Kept(PartitionIndexEntriesFloorBytes, Buffers.ByteKeys.Instance), null)
            ?? _partitionIndexes!;
        byte[] named = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(partition, out ArraySegment<byte> whole)
            && whole.Offset == 0 && whole.Count == whole.Array!.Length ? whole.Array : partition.ToArray();
        if (found.TryGet(named, out PartitionIndexEntry? known))
        {
            return known;
        }

        byte[] key = PartitionIndexEntry.TreeKeyOf(partition.Span);
        PartitionIndexEntry? entry = await Levels.PartitionIndexes.FindAsync(key, Pages, cancellationToken).ConfigureAwait(false) is { } tree
            ? PartitionIndexEntry.FromBytes(tree.Key.Span, tree.Value.Span)
            : null;
        found.Keep(named, entry, 96 + named.Length + (entry is null ? 0 : (2L * entry.ObjectKey.Length) + (16L * entry.Covered.Count)), out entry);
        return entry;
    }

    /// <summary>The entry <paramref name="value"/> holds, a value of a page of the version's trees, parsed once (<see cref="EntryMemo.OfValue"/>).</summary>
    internal ObjectEntry EntryOf(ReadOnlyMemory<byte> value) => _objects.Entries.OfValue(value);

    /// <summary>
    /// Every entry of level <paramref name="level"/>, in key order, with the object it names: parsed once a page through the
    /// handle's memo of entries, as a walk parses them (<see cref="EntryMemo"/>), where a plan of the compactions parsed every
    /// entry of every level again at each pass, 0.5 KB an object.
    /// </summary>
    internal async IAsyncEnumerable<(TreeEntry Entry, ObjectEntry Parsed)> EntriesAsync(
        int level, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (PositionedLeaf leaf in Levels[level].WalkLeavesAsync(Pages, 0, long.MaxValue, null, cancellationToken).ConfigureAwait(false))
        {
            TreePage.LeafReader entries = new TreePage.LeafReader(leaf.Page);
            ObjectEntry?[]? slots = _objects.Entries.SlotsOf(leaf.Page, entries.Count);
            for (int index = 0; entries.TryRead(out TreeEntry held); index++)
            {
                yield return (held, EntryMemo.Of(slots, index, held.Value));
            }
        }
    }

    // The bytes of the partition index entries a version keeps found whatever the registry asks (PartitionIndexAsync): with
    // the handle's other floors, what forty handles read was all kept after two turns of the slow timer (2026-11-16).
    private const long PartitionIndexEntriesFloorBytes = 1L << 20;

    // The partition index entries the version's questions found, by partition (PartitionIndexAsync).
    private ClockMemo<byte[], PartitionIndexEntry?>? _partitionIndexes;

    /// <summary>The bytes the version's memo of partition index entries holds now.</summary>
    internal long HeldBytes => Volatile.Read(ref _partitionIndexes)?.Held ?? 0;

    /// <summary>Lets go of up to <paramref name="bytes"/> of the entries found above the floor, only what no question found since the timer's turn before when <paramref name="stale"/>.</summary>
    internal long LetGo(long bytes, bool stale) => Volatile.Read(ref _partitionIndexes)?.LetGo(bytes, stale) ?? 0;

    /// <summary>
    /// The root of <paramref name="level"/>'s tree as the key walks of the version share it, read the
    /// first time one asks; null for an empty level.
    /// </summary>
    internal ValueTask<ParsedPage?> RootAsync(int level, CancellationToken cancellationToken)
    {
        ParsedPage?[] roots = Volatile.Read(ref _roots) ?? Roots();
        if (Volatile.Read(ref roots[level]) is { } known)
        {
            return new ValueTask<ParsedPage?>(known);
        }

        DatasetTree tree = Levels[level];
        return tree.IsEmpty ? default : ReadRootAsync(roots, level, tree, cancellationToken);
    }

    /// <summary>
    /// Whether a row <paramref name="filter"/> selects may lie in this version, from the summaries
    /// of the pages already in hand, its header's and those the handle kept: false is a proof, and a
    /// page that would have to be read makes the answer true.
    /// </summary>
    internal bool MayMatch(VortexExpr filter)
    {
        SummaryPruner pruner = new SummaryPruner(filter);
        SummaryColumns wanted = new SummaryColumns(pruner.Paths);
        foreach ((int _, DatasetTree tree) in Levels.Occupied())
        {
            if (MayMatch(tree.Root, tree.Depth, pruner, wanted))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Borrows one of the version's data objects, open with the index fragments its entry names.
    /// The caller disposes the lease when it is done reading.
    /// </summary>
    /// <exception cref="ObjectNotFoundException">
    /// The object is gone: this version fell out of the retention window and vacuum took it.
    /// </exception>
    /// <summary>Whether the handle holds the object <paramref name="entry"/> names open, so that a rent of it reads nothing.</summary>
    internal bool HoldsOpen(ObjectEntry entry) => _objects.Holds(entry);

    // The version's rollups decoded, in the order a choice takes them, made by the first question that asks (RollupsAsync).
    private RollupEntry[]? _rollups;

    /// <summary>
    /// The version's rollups, decoded, the highest rank first, then each level's in the order of their keys: decoded once for
    /// the versions a handle moves through that hold the same, where each question a rollup may answer decoded every one
    /// again, two fifths of a count by service over 370 rollups.
    /// </summary>
    internal async ValueTask<RollupEntry[]> RollupsAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _rollups) is { } known)
        {
            return known;
        }

        List<RollupEntry> decoded = [];
        await foreach (TreeEntry entry in Levels.Rollups.EnumerateAsync(Pages, cancellationToken).ConfigureAwait(false))
        {
            decoded.Add(RollupEntry.FromBytes(entry.Key.Span, entry.Value.Span));
        }

        RollupEntry[] sorted = [.. decoded];
        Array.Sort(sorted, static (left, right) =>
            left.Rank != right.Rank ? right.Rank.CompareTo(left.Rank)
            : left.Level != right.Level ? left.Level.CompareTo(right.Level)
            : left.FirstKey.Span.SequenceCompareTo(right.FirstKey.Span));
        return Interlocked.CompareExchange(ref _rollups, sorted, null) ?? sorted;
    }

    /// <summary>
    /// A lease of the object <paramref name="entry"/> names, open. A caller that will read its rows says so
    /// (<paramref name="rows"/>), and an object that goes little past its tail is then opened whole
    /// (<see cref="ObjectCache.WholeBytesUnder"/>).
    /// </summary>
    internal async ValueTask<ObjectLease> RentAsync(ObjectEntry entry, CancellationToken cancellationToken, bool rows = false)
    {
        try
        {
            if (entry.IsResolved)
            {
                return await _objects.RentAsync(entry, Pages, cancellationToken, rows).ConfigureAwait(false);
            }

            // A vector out of line is read beside the object's open, which does not wait on it.
            Task<ObjectLease> renting = _objects.RentAsync(entry, Pages, cancellationToken, rows).AsTask();
            try
            {
                await entry.ResolveAsync(Pages, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // The lease the rent hands back goes back at once; a rent that failed as well has
                // nothing to return, and the failure already raised says more.
                await ((Task)renting).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (renting.IsCompletedSuccessfully)
                {
                    await (await renting.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
                }

                VortexTelemetry.Ended(renting, "dataset.rent");
                throw;
            }

            return await renting.ConfigureAwait(false);
        }
        catch (ObjectNotFoundException missing) when (!DatasetVacuum.IsLost(missing))
        {
            throw DatasetVacuum.Lost(entry.Key, Version, missing);
        }
    }

    /// <summary>
    /// The table of contents of the object <paramref name="entry"/> names: its entry's, or the one its own file holds when
    /// the entry keeps a lean one (<see cref="Indexes.ObjectContents.InFile"/>). The object is then opened, which brings
    /// it whole, the entry takes its table, and the object is left open in the handle's cache for the read that follows.
    /// A question does not ask for it, and reads a small object through its open. What sums an object's counts or
    /// verifies its indexes does.
    /// </summary>
    internal async ValueTask<Indexes.ObjectContents?> ContentsAsync(ObjectEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Contents is { InFile: true })
        {
            ObjectLease lease = await RentAsync(entry, cancellationToken).ConfigureAwait(false);
            await using (lease.ConfigureAwait(false))
            {
                if (await ObjectCache.ContentsInAsync(lease.File, cancellationToken).ConfigureAwait(false) is { } whole)
                {
                    entry.Adopt(whole);
                }
            }
        }

        return entry.Contents;
    }

    /// <summary>The roots of the levels, none read yet: made once a key walk first asks for one.</summary>
    private ParsedPage?[] Roots()
    {
        ParsedPage?[] roots = new ParsedPage?[Levels.Count];
        return Interlocked.CompareExchange(ref _roots, roots, null) ?? roots;
    }

    private async ValueTask<ParsedPage?> ReadRootAsync(ParsedPage?[] roots, int level, DatasetTree tree, CancellationToken cancellationToken)
    {
        ParsedPage root = await ParsedPage.ReadAsync(Pages, _objects.Entries, tree.Root, cancellationToken).ConfigureAwait(false);
        return Interlocked.CompareExchange(ref roots[level], root, null) ?? root;
    }

    /// <summary>The roots of every occupied level read, as a walk reads them first: then in hand.</summary>
    internal async ValueTask ReadRootsAsync(CancellationToken cancellationToken)
    {
        foreach ((int level, DatasetTree _) in Levels.Occupied())
        {
            await RootAsync(level, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The smallest and the largest value an integer column holds in the version, as the summaries of
    /// its levels' root pages bound them, the loosest of their entries';
    /// null when a root is not in hand, an entry says nothing of the column, or its bounds are no
    /// integers a long holds. No page is read for it. Once every root was in hand, the version keeps
    /// what they gave the column, which a question over it asked again at each ask.
    /// </summary>
    internal Aggregating.KeyBounds? Bounds(string path)
    {
        // The roots never change: the bounds a question over the column worked out are every next one's.
        if (Volatile.Read(ref _bounds) is { } known && string.Equals(known.Path, path, StringComparison.Ordinal))
        {
            return known.Bounds;
        }

        SummaryColumns wanted = new SummaryColumns([path]);
        long min = long.MaxValue;
        long max = long.MinValue;
        bool any = false;
        for (int level = 0; level < Levels.Count; level++)
        {
            DatasetTree tree = Levels[level];
            if (tree.IsEmpty)
            {
                continue;
            }

            ReadOnlyMemory<byte> page;
            try
            {
                if (!Pages.TryGetInHand(tree.Root, out page))
                {
                    return null;
                }
            }
            catch (TornCommitException)
            {
                return null;
            }

            if (tree.Depth == 1)
            {
                foreach (TreeEntry leaf in TreePage.ReadLeaf(page))
                {
                    if (!Widen(ObjectSummaries.Of(ObjectEntry.SummaryOf(leaf.Value).Span, wanted), path, ref min, ref max))
                    {
                        return Known(path, null);
                    }
                }
            }
            else
            {
                IReadOnlyList<InternalEntry> children = TreePage.ReadInternal(page);
                for (int c = 0; c < children.Count; c++)
                {
                    InternalEntry child = children[c];
                    if (child.Summary.IsEmpty || !Widen(ObjectSummaries.Of(ObjectSummaryFold.SummariesOf(child.Summary.Span, out _), wanted), path, ref min, ref max))
                    {
                        return Known(path, null);
                    }
                }
            }

            any = true;
        }

        return Known(path, any && min <= max ? new Aggregating.KeyBounds(min, max) : null);
    }

    /// <summary>The bounds of the column <see cref="Bounds"/> worked out last, from every root in hand; null before.</summary>
    private KnownBounds? _bounds;

    /// <summary>Whether an object of the version keeps counts: 1, 0, or -1 before a walk found out.</summary>
    private int _keepsCounts = -1;

    /// <summary>Whether an object of the version may keep counts: false once a walk found none (<see cref="KeepsCountsAsync"/>).</summary>
    internal bool MayKeepCounts => Volatile.Read(ref _keepsCounts) != 0;

    /// <summary>
    /// Whether an object of the version keeps counts (<see cref="Indexes.ObjectContents.Counts"/>), which the states
    /// an aggregation asks for may come from: found by a walk of its entries the first time it is asked, and known after,
    /// so that the questions on a version none of whose objects keeps counts walk nothing more than their rows.
    /// </summary>
    internal async ValueTask<bool> KeepsCountsAsync(CancellationToken cancellationToken)
    {
        int known = Volatile.Read(ref _keepsCounts);
        if (known >= 0)
        {
            return known == 1;
        }

        bool any = false;
        await foreach (PositionedObject held in WalkAsync(null, 0, long.MaxValue, null, cancellationToken).ConfigureAwait(false))
        {
            // An entry that keeps a lean table says whether its object's own table names counts.
            if (held.Entry.Contents is { Counts.Count: > 0 } or { CountsInFile: true })
            {
                any = true;
                break;
            }
        }

        Volatile.Write(ref _keepsCounts, any ? 1 : 0);
        return any;
    }

    /// <summary>Keeps <paramref name="bounds"/> as the column's, worked out from every root of the version, and returns them.</summary>
    private Aggregating.KeyBounds? Known(string path, Aggregating.KeyBounds? bounds)
    {
        Volatile.Write(ref _bounds, new KnownBounds(path, bounds));
        return bounds;
    }

    /// <summary>A column's bounds, as <see cref="Bounds"/> worked them out.</summary>
    private sealed record KnownBounds(string Path, Aggregating.KeyBounds? Bounds);

    /// <summary>The bounds <paramref name="min"/> and <paramref name="max"/> widened to the column's summary; false when it gives none a long holds.</summary>
    private static bool Widen(ObjectSummaries summaries, string path, ref long min, ref long max)
    {
        if (!summaries.TryGet(path, out ColumnSummary column) || !column.HasMin || !column.HasMax)
        {
            return false;
        }

        if (column.Min.Kind == FilterLiteralKind.Signed && column.Max.Kind == FilterLiteralKind.Signed)
        {
            min = Math.Min(min, column.Min.SignedValue);
            max = Math.Max(max, column.Max.SignedValue);
            return true;
        }

        if (column.Min.Kind == FilterLiteralKind.Unsigned && column.Max.Kind == FilterLiteralKind.Unsigned && column.Max.UnsignedValue <= long.MaxValue)
        {
            min = Math.Min(min, (long)column.Min.UnsignedValue);
            max = Math.Max(max, (long)column.Max.UnsignedValue);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Whether a row the pruner keeps may lie under the page <paramref name="reference"/> names, from
    /// the pages in hand alone. A page that is not, or that an open read holds torn, is one the answer
    /// cannot see past: it may match, and the read that comes to it says what is wrong with it.
    /// </summary>
    private bool MayMatch(PageReference reference, int depth, SummaryPruner pruner, SummaryColumns wanted)
    {
        ReadOnlyMemory<byte> page;
        try
        {
            if (!Pages.TryGetInHand(reference, out page))
            {
                return true;
            }
        }
        catch (TornCommitException)
        {
            return true;
        }

        if (depth == 1)
        {
            foreach (TreeEntry leaf in TreePage.ReadLeaf(page))
            {
                if (ObjectSummaries.Of(ObjectEntry.SummaryOf(leaf.Value).Span, wanted).MayMatch(pruner, leaf.Rows))
                {
                    return true;
                }
            }

            return false;
        }

        foreach (InternalEntry child in TreePage.ReadInternal(page))
        {
            bool refuted = !child.Summary.IsEmpty
                && !ObjectSummaries.Of(ObjectSummaryFold.SummariesOf(child.Summary.Span, out _), wanted).MayMatch(pruner, child.Rows);
            if (!refuted && MayMatch(child.Child, depth - 1, pruner, wanted))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The subtrees of <paramref name="level"/> a walk enters: those <paramref name="mayMatch"/> keeps, past those
    /// <paramref name="covered"/> takes; null for all of them.
    /// </summary>
    private static Func<InternalEntry, bool>? Kept(Func<InternalEntry, bool>? mayMatch, Func<int, InternalEntry, bool>? covered, int level) =>
        covered is null ? mayMatch : Uncovered(mayMatch, covered, level);

    /// <summary>
    /// <see cref="Kept"/> under <paramref name="covered"/>, apart so that a walk with nothing covered builds no closure: one
    /// over a method's parameters is built as the method starts.
    /// </summary>
    private static Func<InternalEntry, bool> Uncovered(Func<InternalEntry, bool>? mayMatch, Func<int, InternalEntry, bool> covered, int level) =>
        mayMatch is null ? node => !covered(level, node) : node => mayMatch(node) && !covered(level, node);

    /// <summary>
    /// Whether a step of another level falls inside the key span of the subtree level
    /// <paramref name="ruledOut"/> stands at, which is the smallest step: its rows and that step's then
    /// interleave in the merge. A step at the subtree's largest key comes before it from a lower level only.
    /// </summary>
    private static bool Interleaves(TreeWalk[] walks, bool[] live, int ruledOut)
    {
        ReadOnlySpan<byte> largest = walks[ruledOut].Subtree.MaxKey.Span;
        for (int i = 0; i < walks.Length; i++)
        {
            if (i == ruledOut || !live[i])
            {
                continue;
            }

            int order = TreePage.Compare(walks[i].Key, largest);
            if (order < 0 || (order == 0 && i < ruledOut))
            {
                return true;
            }
        }

        return false;
    }
}
