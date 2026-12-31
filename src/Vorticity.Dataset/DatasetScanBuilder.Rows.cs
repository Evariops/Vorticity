using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Keys;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.RowEncoding;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Dataset;

internal sealed partial class DatasetScanBuilder
{
    /// <summary>
    /// The scan of an object's rows, which reads ahead (<see cref="ScanBuilder.WithReadsAhead"/>) but for an aggregation's
    /// lane, granted its own, one of objects answered side by side, a scan of a take or in the key's order, or one asked to
    /// read nothing ahead, or to decode several batches ahead, whose reads go as far.
    /// </summary>
    private ScanBuilder ReadsAhead(ScanBuilder scan) =>
        _readAheadGranted || _fannedOut || _options.Prefetch != 1 || _take is not null || _orderPaths is not null
            ? scan
            : scan.WithReadsAhead();

    /// <summary>
    /// A lease of <paramref name="held"/>: for a scan that reads keys of variant columns, an object of level 0
    /// through the node's memo of it shredded in memory, which parses its keys once; the object itself otherwise. The
    /// question keeps what its scans read of the object until the last of its leases is given back (<see cref="Reads"/>).
    /// A caller that reads the object's rows says so (<paramref name="rows"/>): an object that goes little past its tail is
    /// then opened whole (<see cref="ObjectCache.WholeBytesUnder"/>). An object opened ahead is taken over: its open handed
    /// over by the caller (<paramref name="opened"/>), the one the scan's opener started, or the one its question's started
    /// for the pieces its lanes read (<see cref="DatasetScanSource.Opener"/>).
    /// </summary>
    private async ValueTask<ObjectLease> RentAsync(PositionedObject held, CancellationToken cancellationToken, bool rows = false, Task<ObjectLease>? opened = null)
    {
        // Once a scan, the memo lets go of the objects that have left level 0 since it last looked.
        if (!_memoChecked)
        {
            _memoChecked = true;
            try
            {
                await _dataset.LevelZero.ForgetMovedAsync(_version, cancellationToken).ConfigureAwait(false);
            }
            catch when (opened is not null)
            {
                await ObjectOpener.GiveBackAsync(opened).ConfigureAwait(false);
                throw;
            }
        }

        ObjectLease lease = ThroughMemo(held, _variantKeys)
            ? await _dataset.LevelZero.RentAsync(_dataset, _version, held.Entry, _variantKeys!, cancellationToken).ConfigureAwait(false)
            : (opened ?? _opener?.TakeAsync(held.Entry) ?? _question?.Opener?.TakeAsync(held.Entry)) is { } ahead

            // The open was started by an opener of this scan or its question, before the scan came to it (ObjectOpener).
            ? await ahead.ConfigureAwait(false)
            : await _version.RentAsync(held.Entry, cancellationToken, rows).ConfigureAwait(false);
        if (lease.IsCopy)
        {
            HashSet<UInt128> copies = LazyInitializer.EnsureInitialized(ref _copies);
            lock (copies)
            {
                copies.Add(held.Entry.Uid);
            }
        }

        return lease.HeldBy(Reads);
    }

    /// <summary>
    /// Whether a scan that reads the keys <paramref name="keys"/> of variant columns, null for none, rents
    /// <paramref name="held"/> through the memo of level 0 (<see cref="LevelZeroMemo"/>), which opens the object itself where
    /// it holds no copy: an object no opener opens ahead, whose lease nothing would take.
    /// </summary>
    internal static bool ThroughMemo(in PositionedObject held, IReadOnlyDictionary<string, string[]>? keys) => held.Level == 0 && keys is { Count: > 0 };

    /// <summary>Whether objects of the version may be opened ahead of the scan: none is where it rents them all through the memo of level 0.</summary>
    private bool MayOpenAhead => _variantKeys is not { Count: > 0 } || _version.Levels.Count > 1;

    private bool _memoChecked;

    // The objects a rent of this scan gave as a copy written again in memory (ObjectLease.IsCopy), whose entries' regions,
    // marks and sparse index, lie in the object and not in the copy: read whole, by no granule. Null for none, as most scans.
    private HashSet<UInt128>? _copies;

    /// <summary>Whether a rent of this scan gave the object <paramref name="uid"/> names as a copy (<see cref="ObjectLease.IsCopy"/>).</summary>
    private bool Copied(UInt128 uid)
    {
        if (_copies is not { } copies)
        {
            return false;
        }

        lock (copies)
        {
            return copies.Contains(uid);
        }
    }

    /// <summary>
    /// The conjunct of <paramref name="filter"/> that looks one value of a declared identifier up, or a few,
    /// <c>id == v</c> or <c>id IN (…)</c> on a column of its own or a key of the attributes read in its class
    /// (<c>Attributes['user'].AsString()</c>), never null: what the identifier's index answers object by object with no open
    /// of the object (<see cref="VortexDataset.LookupAsync"/>). Null for any other filter.
    /// </summary>
    internal static VortexExpr? LookupOf(VortexExpr? filter, IReadOnlyList<string> identifiers)
    {
        if (filter is null || identifiers.Count == 0)
        {
            return null;
        }

        List<VortexExpr> conjuncts = [];
        GroupPredicates.Conjuncts(filter, conjuncts);
        foreach (VortexExpr conjunct in conjuncts)
        {
            // A key's comparison stands behind the fence of a path, which a lookup reads through as an evaluation does.
            FieldExpr? field = (conjunct is VariantFilterExpr fenced ? fenced.Inner : conjunct) switch
            {
                ComparisonExpr { Op: ComparisonOp.Equal } equal when equal.Value.Kind != FilterLiteralKind.Null => equal.Field,
                InExpr inList when inList.Values.Count > 0 && !HoldsNull(inList.Literals) => inList.Field,
                _ => null,
            };
            string? named = field switch
            {
                ColumnFieldExpr => field.Path,
                VariantFieldExpr path => path.Text,
                _ => null,
            };
            if (named is null)
            {
                continue;
            }

            foreach (string identifier in identifiers)
            {
                if (string.Equals(identifier, named, StringComparison.Ordinal))
                {
                    return conjunct;
                }
            }
        }

        return null;

        static bool HoldsNull(FilterLiteral[] values)
        {
            foreach (FilterLiteral value in values)
            {
                if (value.Kind == FilterLiteralKind.Null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The filter's lookup of an identifier (<see cref="LookupOf"/>), for a scan of rows that reads them in the tree's order
    /// with its indexes; null otherwise.
    /// </summary>
    private VortexExpr? Lookup
    {
        get
        {
            if (!_lookupKnown)
            {
                _lookup = _indexes && _orderPaths is null && _take is null && LookupColumns(out _)
                    ? LookupOf(_filter, _version.Header.Identifiers)
                    : null;
                _lookupKnown = true;
            }

            return _lookup;
        }
    }

    /// <summary>
    /// The columns a lookup reads its rows for: the projected ones, whole, which the filter's must be among; null in
    /// <paramref name="columns"/> for every one. False when the projection keeps part of a column, or leaves out a column
    /// the filter reads.
    /// </summary>
    private bool LookupColumns(out int[]? columns)
    {
        // Worked out once a builder: it depends on the projection, the filter and the schema alone, and LooksUp asks it of
        // every object, an array, a set and the filter's fields each time.
        if (_lookupColumns is { } known && ReferenceEquals(known.Filter, _filter))
        {
            columns = known.Columns;
            return known.Holds;
        }

        bool holds = LookupColumnsOnce(out columns);
        _lookupColumns = new LookupColumnsFound(holds, columns, _filter);
        return holds;
    }

    // What LookupColumns found, and the filter it found it of: one reference, so a reader beside the writer sees all of it.
    private LookupColumnsFound? _lookupColumns;

    private sealed record LookupColumnsFound(bool Holds, int[]? Columns, VortexExpr? Filter);

    private bool LookupColumnsOnce(out int[]? columns)
    {
        columns = null;
        if (_mask is not { IsAll: false } mask)
        {
            return true;
        }

        DType schema = _version.Schema.DType;
        int count = mask.SelectedCount(schema.FieldCount);
        int[] fields = new int[count];
        for (int i = 0; i < count; i++)
        {
            if (!mask.SelectedMask(i).IsAll)
            {
                return false;
            }

            fields[i] = mask.SelectedField(i);
        }

        HashSet<string> named = new HashSet<string>(StringComparer.Ordinal);
        _filter?.CollectFields(named);
        foreach (string path in named)
        {
            int field = schema.IndexOfField(path);
            if (field < 0 || Array.IndexOf(fields, field) < 0)
            {
                return false;
            }
        }

        columns = fields;
        return true;
    }

    /// <summary>
    /// Whether the rows of the object <paramref name="held"/> are found by its identifier's index rather than by its open, when
    /// the scan looks a value up (spec B, 5): an object with no row marked whose entry carries a table of contents that names
    /// its index directory, where a lookup, which asks for each column it reads apart, a request more for each past the
    /// first, weighs less than the footer an open reads whole before the same reads.
    /// </summary>
    internal bool LooksUp(in PositionedObject held)
    {
        ObjectEntry entry = held.Entry;
        if (entry.HasDeletions || entry.Contents is not { DirectoryRegion: not null })
        {
            return false;
        }

        int columns = LookupColumns(out int[]? read) && read is not null ? read.Length : FieldsRead().Length;
        return Math.Max(columns - 1, 0) * (double)_version.Costs.Profile.RequestBytes < PathCosts.OpenBytes(entry);
    }

    /// <summary>Whether <paramref name="held"/> holds the version's own columns, whose rows a read of its chunks gives as they are.</summary>
    private bool OwnColumns(in PositionedObject held)
    {
        try
        {
            return _version.Schema.Holds(held.Entry);
        }
        catch (VortexFormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// The filter's lookup when <paramref name="held"/> takes it: an object the scan covers whole, of the version's own
    /// columns, whose rows a lookup finds for less than an open (<see cref="LooksUp"/>); null otherwise.
    /// </summary>
    private VortexExpr? LookupFor(in PositionedObject held)
    {
        if (Lookup is not { } lookup || Covered(held) != held.Entry.Rows || !LooksUp(held))
        {
            return null;
        }

        try
        {
            return _version.Schema.Holds(held.Entry) ? lookup : null;
        }
        catch (VortexFormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The scan of a lookup of an identifier: the objects the walk keeps that take the lookup (<see cref="LookupFor"/>)
    /// looked up together, <see cref="LookupsAhead"/> ahead of the one given at most, as many reads in flight as the session
    /// lets be, and the objects' rows given in the tree's order;
    /// an object that does not take it, a small one whose footer an open reads in a request, read as the scan reads any,
    /// <see cref="LookupReads"/> of them at once, or more that a request each reads (<see cref="ObjectsAhead"/>), the rows they
    /// keep copied. A lookup takes four round trips whatever the
    /// object holds, and an open and a read of a small object two or three: thirty objects one after the other would wait
    /// for 120, or for 60 to 90.
    /// </summary>
    private async IAsyncEnumerable<RecordBatch> LookedUpAsync(VortexExpr lookup, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        LookupColumns(out int[]? columns);
        // The objects the walk keeps and how each is read, in arrays the dataset keeps for its next lookup, which a lookup
        // beside this one makes its own of: they hold references, which no block of the pool holds, and a list of them grew
        // by copies into new arrays, 160 KB a lookup over 600 objects. Until its read is chosen, an object's slot says
        // whether its partition's index may answer for it, in place of whether it is looked up.
        LookupArrays arrays = Interlocked.Exchange(ref _dataset.KeptLookupArrays, null) ?? new LookupArrays();
        (PositionedObject Held, Task<List<RecordBatch>?>? Found, bool Looked)[] objects = arrays.Objects;
        int count = 0;
        using CancellationTokenSource stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        SemaphoreSlim? reading = null;
        CopiedAhead? copies = null;
        Read[]? reads = null;

        // The objects the index of a consolidated partition covers are found by it, a page a partition; an object whose blocks
        // hold no value sought is passed over unread. The walk asks the index of each partition it meets before any is awaited:
        // read side by side, thirty days of indexes in one wave, where each awaited in turn cost two round trips, its
        // directory then its page, 61 for the rows of a request over a month.
        PartitionLookup? partitions = PartitionLookup.Of(_dataset, _version, lookup);
        try
        {
            int read = 0;
            await foreach (PositionedObject held in WalkAsync(cancellationToken).ConfigureAwait(false))
            {
                if (Covered(held) > 0)
                {
                    bool indexed = partitions is not null && Covered(held) == held.Entry.Rows && !held.Entry.HasDeletions && OwnColumns(held);
                    if (count == objects.Length)
                    {
                        Grown(ref objects, count);
                    }

                    objects[count++] = (held, null, indexed);
                    if (indexed)
                    {
                        partitions!.Ahead(held, stopped.Token);
                    }
                }
            }

            int kept = 0;
            long ahead = 0;

            // How each object kept is read, and the rows it may hold while it waits for its turn; cleared at the end.
            reads = arrays.Reads.Length >= count ? arrays.Reads : arrays.Reads = new Read[(int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(count, 1))];
            for (int o = 0; o < count; o++)
            {
                (PositionedObject held, _, bool indexed) = objects[o];
                if (indexed && await partitions!.BlocksAsync(held, cancellationToken).ConfigureAwait(false) is { } located)
                {
                    if (located.Blocks.Length == 0)
                    {
                        if (_metrics is { } metrics)
                        {
                            lock (metrics)
                            {
                                metrics.ObjectsPassedByPartitionIndex++;
                            }
                        }

                        continue;
                    }

                    // A value many of the object's units hold: the object read as any, at its turn, on the scan's lanes, its
                    // filter's key alone in a first pass. Looked up, a user of a week of S2's logs read 19.6 M rows of each object
                    // of 42.8 M through the units, its variant whole, one object after another: 222 s.
                    if (located.Blocks.Length >= DenseUnits && (long)located.Blocks.Length * located.BlockRows > held.Entry.Rows / DenseShare)
                    {
                        reads[kept] = new Read(ReadKind.AtTurn, null, 0, 0);
                        objects[kept++] = (held, null, false);
                        continue;
                    }

                    reads[kept] = new Read(ReadKind.Blocks, located.Blocks, located.BlockRows, (long)located.Blocks.Length * located.BlockRows);
                }
                else
                {
                    // A lookup by an object's own postings learns the rows it finds as it reads them: bounded by the count
                    // alone. An object read as any keeps copies of the rows its filter keeps, its reads few at once.
                    bool looked = LookupFor(held) is not null;
                    reads[kept] = new Read(looked ? ReadKind.Lookup : ReadKind.Rows, null, 0, 0);
                    read += looked ? 0 : 1;
                }

                // Looked up as soon as its units are known, while the window from the first object allows: started once
                // every partition's were, the read of the one object of a request's rows over a week waited on the
                // slowest page, two round trips more.
                objects[kept] = (held, null, reads[kept].Kind != ReadKind.Rows);
                if (reads[kept].Kind != ReadKind.Rows && kept <= ObjectsAhead(held, LookupsAhead) && (kept == 0 || ahead + reads[kept].Rows <= LookupRowsAhead))
                {
                    objects[kept] = (held, StartAsync(reads[kept], held, lookup, columns, reading, copies, stopped.Token), true);
                    ahead += reads[kept].Rows;
                }

                kept++;
            }

            Array.Clear(objects, kept, count - kept);
            count = kept;

            // Objects read as rows, two or more, read ahead together; one alone is read when its turn comes, as a scan reads it.
            if (read > 1)
            {
                reading = new SemaphoreSlim(LookupReads);
                copies = new CopiedAhead(_work);
                for (int i = 0; i < count; i++)
                {
                    if (reads[i].Kind == ReadKind.Rows)
                    {
                        reads[i] = reads[i] with { Kind = ReadKind.Ahead };
                    }
                }
            }

            int started = 0;
            for (int o = 0; o < count; o++)
            {
                // The one before given, what it found let go: the scan has moved past its batches. Held to the scan's end,
                // every object's of a user's rows over a week of S2's logs were.
                if (o > 0 && objects[o - 1].Found is { } given)
                {
                    ahead -= reads[o - 1].Rows;
                    objects[o - 1] = (objects[o - 1].Held, null, objects[o - 1].Looked);
                    foreach (RecordBatch batch in await given.ConfigureAwait(false) ?? [])
                    {
                        batch.Dispose();
                    }
                }

                // The objects after this one started while they are within ObjectsAhead of it and the rows they may hold,
                // with those of the ones started before, within LookupRowsAhead; this one whatever it holds. Each holds what
                // it finds until its turn.
                for (; started < count && started <= o + ObjectsAhead(objects[started].Held, LookupsAhead); started++)
                {
                    if (objects[started].Found is not null || reads[started].Kind is ReadKind.Rows or ReadKind.AtTurn)
                    {
                        continue;
                    }

                    if (started > o && ahead + reads[started].Rows > LookupRowsAhead)
                    {
                        break;
                    }

                    PositionedObject next = objects[started].Held;
                    objects[started] = (next, StartAsync(reads[started], next, lookup, columns, reading, copies, stopped.Token), objects[started].Looked);
                    ahead += reads[started].Rows;
                }

                (PositionedObject held, Task<List<RecordBatch>?>? found, bool looked) = objects[o];
                if (looked)
                {
                    await foreach (RecordBatch batch in FoundAsync(held, await found!.ConfigureAwait(false), cancellationToken).ConfigureAwait(false))
                    {
                        yield return batch;
                    }

                    continue;
                }

                // Read again below when there was no room for its copies, or someone lacked theirs.
                if (found is not null && await found.ConfigureAwait(false) is { } copied && copies!.TryTake(copied))
                {
                    foreach (RecordBatch batch in copied)
                    {
                        yield return batch;
                    }

                    continue;
                }

                await foreach (RecordBatch batch in RowsAsync(held, 1, cancellationToken).ConfigureAwait(false))
                {
                    yield return batch;
                }
            }
        }
        finally
        {
            // A scan stopped or failed: the lookups and the reads still on their way are called off and end, and what they
            // found is let go; so are the partitions' indexes asked ahead.
            await stopped.CancelAsync().ConfigureAwait(false);
            if (partitions is not null)
            {
                await partitions.SettleAsync().ConfigureAwait(false);
            }

            for (int i = 0; i < count; i++)
            {
                Task<List<RecordBatch>?>? found = objects[i].Found;
                if (found is null)
                {
                    continue;
                }

                await ((Task)found).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (found.IsCompletedSuccessfully)
                {
                    foreach (RecordBatch batch in await found.ConfigureAwait(false) ?? [])
                    {
                        if (copies is null)
                        {
                            batch.Dispose();
                        }
                        else
                        {
                            copies.Release(batch);
                        }
                    }
                }

                VortexTelemetry.Ended(found, "dataset.read_ahead");
            }

            reading?.Dispose();
            copies?.Dispose();
            if (reads is not null)
            {
                Array.Clear(reads);
            }

            // Kept for the dataset's next lookup, holding none of this one's objects, unless a lookup beside it kept its own.
            Array.Clear(objects, 0, count);
            arrays.Objects = objects;
            if (objects.Length <= LookupArrays.MostKept)
            {
                Interlocked.CompareExchange(ref _dataset.KeptLookupArrays, arrays, null);
            }
        }
    }

    /// <summary>Makes <paramref name="array"/>, full to <paramref name="count"/>, one twice as long holding the same.</summary>
    private static void Grown<T>(ref T[] array, int count)
    {
        T[] larger = new T[2 * array.Length];
        Array.Copy(array, larger, count);
        array = larger;
    }

    /// <summary>
    /// The arrays a lookup's walk keeps its objects and their reads in, which the dataset keeps between its lookups
    /// (<see cref="VortexDataset.KeptLookupArrays"/>): grown to the most objects a lookup kept, below <see cref="MostKept"/>.
    /// </summary>
    internal sealed class LookupArrays
    {
        /// <summary>The most objects a dataset keeps the arrays of: a wider lookup's go to the collector with it.</summary>
        internal const int MostKept = 1 << 16;

        /// <summary>The objects the walk kept, each with its lookup started and whether it was looked up.</summary>
        internal (PositionedObject Held, Task<List<RecordBatch>?>? Found, bool Looked)[] Objects = new (PositionedObject, Task<List<RecordBatch>?>?, bool)[64];

        /// <summary>How each object kept is read.</summary>
        internal Read[] Reads = [];
    }

    /// <summary>
    /// The read of <paramref name="held"/> a lookup's scan starts ahead of its turn, as <paramref name="read"/> says: by the units
    /// its partition's index placed, by its own postings, or as any, <paramref name="reading"/> letting few at once.
    /// </summary>
    private Task<List<RecordBatch>?> StartAsync(
        Read read, PositionedObject held, VortexExpr lookup, int[]? columns, SemaphoreSlim? reading, CopiedAhead? copies, CancellationToken cancellationToken) =>
        read.Kind switch
        {
            ReadKind.Blocks => _dataset.ReadBlocksAsync(held.Entry, read.Blocks!, read.BlockRows, lookup, columns, cancellationToken).AsTask(),
            ReadKind.Lookup => _dataset.LookupAsync(held.Entry, lookup, columns, cancellationToken).AsTask(),
            ReadKind.Ahead => ReadAheadAsync(held, reading!, copies!, cancellationToken),
            _ => throw new InvalidOperationException($"An object read {read.Kind} is read at its turn."),
        };

    /// <summary>The objects a lookup's scan reads as rows at once, those that do not take the lookup, past the small ones.</summary>
    private const int LookupReads = 16;

    /// <summary>
    /// How far ahead of the object given <paramref name="held"/> may be read: <paramref name="most"/> objects, or as many as a
    /// walk asks small reads of (<see cref="SmallReads"/>) for one a single request reads whole, its open and its rows
    /// (<see cref="ReadWhole"/>), which holds little while it waits. A row sought by an identifier among 1 108 objects of 16
    /// to 24 KB waited 78 round trips at sixteen objects at once.
    /// </summary>
    private int ObjectsAhead(in PositionedObject held, int most) => ReadWhole(held) ? Math.Max(most, SmallReads.Of(_dataset)) : most;

    /// <summary>Whether an open for its rows reads the object <paramref name="held"/> whole, in one request (<see cref="ObjectCache.WholeBytesUnder"/>).</summary>
    private bool ReadWhole(in PositionedObject held) => held.Entry.Bytes <= ObjectCache.WholeBytesUnder(_dataset.Profile);

    /// <summary>How a lookup's scan reads an object it keeps.</summary>
    internal enum ReadKind : byte
    {
        /// <summary>As a scan reads any, at its turn: the one object a lookup does not take.</summary>
        Rows,

        /// <summary>As a scan reads any, at its turn, though a lookup takes it: a value its units mostly hold.</summary>
        AtTurn,

        /// <summary>As any, read ahead with the others the lookup does not take, its rows copied.</summary>
        Ahead,

        /// <summary>By the units its partition's index places a value sought in.</summary>
        Blocks,

        /// <summary>By its own postings.</summary>
        Lookup,
    }

    /// <summary>How a lookup's scan reads an object it keeps: by what, the units its partition's index placed, and the rows it may hold.</summary>
    internal readonly record struct Read(ReadKind Kind, uint[]? Blocks, int BlockRows, long Rows);

    /// <summary>
    /// The objects a lookup's scan looks up or reads ahead of the one it gives, at most: each holds what it found until its
    /// turn, the spans of the granules that hold a value sought, every column decoded. Every object started at once held all
    /// of them together: a user found in each of the 1 166 objects of a week of S2's logs (T9) ran past 16 GB. Thirty-two
    /// keep the session's reads in flight busy, four or six reads a lookup.
    /// </summary>
    private const int LookupsAhead = 32;

    /// <summary>
    /// The rows the objects a lookup's scan reads ahead may hold, at most, together: the units their partitions' index placed
    /// a value in, every column of them decoded at once. A user of S2's logs lies in 19.6 M rows of each
    /// object of 42.8 M, which go one at a time; a rare value's few granules of many objects together.
    /// </summary>
    private const long LookupRowsAhead = 1 << 22;

    /// <summary>
    /// The share of an object's rows, one in this many, past which the units its partition's index places a value sought in
    /// make the object read as any rather than looked up: its read runs on the scan's lanes and reads its filter's key alone
    /// first, where a lookup reads the filter's columns whole over every unit, on one.
    /// </summary>
    private const int DenseShare = 16;

    /// <summary>
    /// The units a value sought lies in, at least, for an object to be read as any rather than looked up: a small object's
    /// unit or two hold any value sought, which a lookup finds beside the others' in four round trips where its open and
    /// read take two or three, one object after another.
    /// </summary>
    private const int DenseUnits = 8;

    /// <summary>The places of a take whose objects are read ahead together, at most: the rows they copy.</summary>
    private const int TakeAheadPlaces = 1 << 16;

    /// <summary>An object's rows once given, which the scan has let go of: none left for its end to dispose.</summary>
    private static readonly Task<List<RecordBatch>?> Given = Task.FromResult<List<RecordBatch>?>(null);

    /// <summary>
    /// The rows of a take of a few places, compacted (<see cref="TakeAheadPlaces"/> at most), its objects read ahead together,
    /// <see cref="LookupReads"/> at once, or more small ones (<see cref="ObjectsAhead"/>), each one's rows copied, and given
    /// in the tree's order: a top's rows lie in many
    /// objects, a few each, and one object after another waited on its open, then its granules, two round trips an object,
    /// 100 for the 100 slowest of a month of requests. An object alone is read as a scan reads it.
    /// </summary>
    /// <remarks>
    /// The copies are counted in the question's memory, each let go once the consumer asks for the batch after it, as any
    /// scan's batch is valid until then. The window reads ahead the object after the one given whatever it holds, and the
    /// others while there is room for as much again as the copies ahead hold: a read ahead is optional, and one the memory has
    /// no room for, or whose room someone else asks for, is read again as the consumer comes to it, a batch at a time. Held
    /// until the take's end and counted nowhere, the copies of a top of 5 000 rows held 4.9 GB that no budget saw.
    /// </remarks>
    private async IAsyncEnumerable<RecordBatch> TakenAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        List<PositionedObject> objects = [];
        await foreach (PositionedObject held in WalkAsync(cancellationToken, granules: true).ConfigureAwait(false))
        {
            if (Covered(held) > 0)
            {
                objects.Add(held);
            }
        }

        if (objects.Count == 1)
        {
            await foreach (RecordBatch batch in RowsAsync(objects[0], 1, cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }

            yield break;
        }

        using CancellationTokenSource stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using SemaphoreSlim reading = new SemaphoreSlim(LookupReads);
        List<Task<List<RecordBatch>?>> found = new List<Task<List<RecordBatch>?>>(Math.Min(objects.Count, LookupReads));
        using CopiedAhead ahead = new CopiedAhead(_work);
        List<RecordBatch>? giving = null;
        int given = 0;
        try
        {
            // A window of reads ahead of the object the scan yields, the next begun as each is yielded: begun all at once,
            // a task an object waited on the semaphore, and every object's rows read ahead stayed held until their turn.
            int begun = 0;
            for (; begun < objects.Count && begun < ObjectsAhead(objects[begun], LookupReads) && MayReadAhead(begun, 0, ahead); begun++)
            {
                found.Add(ReadAheadAsync(objects[begun], reading, ahead, stopped.Token));
            }

            for (int o = 0; o < objects.Count; o++)
            {
                if (begun == o)
                {
                    // The window held back for want of memory: the object is read at its turn.
                    found.Add(ReadAheadAsync(objects[begun++], reading, ahead, stopped.Token));
                }

                // The read this walk began, above.
                giving = await found[o].ConfigureAwait(false);
                found[o] = Given;
                if (giving is null || !ahead.TryTake(giving))
                {
                    // No room for its copies, or someone lacked theirs.
                    giving = null;
                    await foreach (RecordBatch batch in RowsAsync(objects[o], 1, cancellationToken).ConfigureAwait(false))
                    {
                        yield return batch;
                    }
                }

                for (given = 0; giving is not null && given < giving.Count; given++)
                {
                    RecordBatch batch = giving[given];
                    yield return batch;
                    ahead.Release(batch);
                }

                giving = null;
                for (; begun < objects.Count && begun <= o + ObjectsAhead(objects[begun], LookupReads) && MayReadAhead(begun, o + 1, ahead); begun++)
                {
                    found.Add(ReadAheadAsync(objects[begun], reading, ahead, stopped.Token));
                }
            }
        }
        finally
        {
            // A scan stopped or failed: the batch being given and those after it, the reads still on their way called off and
            // ended, and what they found, are let go.
            for (int b = given; giving is not null && b < giving.Count; b++)
            {
                ahead.Release(giving[b]);
            }

            await stopped.CancelAsync().ConfigureAwait(false);
            foreach (Task<List<RecordBatch>?> rows in found)
            {
                await ((Task)rows).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (rows.IsCompletedSuccessfully && await rows.ConfigureAwait(false) is { } copies && ahead.TryTake(copies))
                {
                    foreach (RecordBatch batch in copies)
                    {
                        ahead.Release(batch);
                    }
                }

                VortexTelemetry.Ended(rows, "dataset.read_ahead");
            }
        }
    }

    /// <summary>
    /// Whether a take's read of the object <paramref name="object"/> starts now, the consumer coming to
    /// <paramref name="next"/>: the next one always, so that its reads overlap the consumer's work; the others while there is
    /// room for as many bytes again as the copies ahead hold.
    /// </summary>
    private static bool MayReadAhead(int @object, int next, CopiedAhead ahead) => @object <= next || ahead.HasRoom;

    /// <summary>
    /// The rows of <paramref name="held"/> the scan keeps, read as the scan reads any object once <paramref name="reading"/>
    /// lets one more be read, or at once when a request reads it whole, each batch that keeps a row copied and counted in
    /// <paramref name="ahead"/>, the scan's own batches being let go as it moves on. Null when there was no room for them: the
    /// object is read as its consumer comes to it.
    /// </summary>
    private async Task<List<RecordBatch>?> ReadAheadAsync(PositionedObject held, SemaphoreSlim reading, CopiedAhead ahead, CancellationToken cancellationToken)
    {
        bool gated = !ReadWhole(held);
        if (gated)
        {
            await reading.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        List<RecordBatch> kept = [];
        try
        {
            await foreach (RecordBatch batch in RowsAsync(held, 1, cancellationToken).ConfigureAwait(false))
            {
                if (batch.SelectedRows > 0)
                {
                    RecordBatch copy = RecordBatch.Own(
                        batch.Arena, batch.RootIndex, batch.StartRow, batch.Schema, batch.Session, batch.SelectionWords, batch.SelectedRows, ahead.Account);
                    kept.Add(copy);
                    ahead.Hold(copy);
                }
            }

            ahead.Waits(kept);
            return kept;
        }
        catch (Exception failure)
        {
            foreach (RecordBatch batch in kept)
            {
                ahead.Release(batch);
            }

            if (failure is VortexMemoryException)
            {
                return null;
            }

            throw;
        }
        finally
        {
            if (gated)
            {
                reading.Release();
            }
        }
    }

    /// <summary>
    /// The copies of the rows read ahead of a scan's consumer: counted in a room of the question's work, those of the objects
    /// read whole let go of when someone else lacks their room (<see cref="Room.LetAheadGo"/>), to be read again.
    /// </summary>
    private sealed class CopiedAhead : IDisposable
    {
        private readonly Room? _room;
        private readonly Lock _gate = new Lock();

        // The objects read whole that the consumer did not come to yet, each its copies.
        private readonly List<List<RecordBatch>> _waiting = [];
        private long _bytes;

        /// <summary>The copies of a scan of <paramref name="work"/>, or of no question when it is null, which count them nowhere.</summary>
        internal CopiedAhead(Work? work)
        {
            _room = work?.OpenRoom();
            if (_room is not null)
            {
                _room.LetAheadGo = LetGo;
            }
        }

        /// <summary>What a copy is counted in, which it may be refused by.</summary>
        internal MemoryAccount Account => _room?.Ahead ?? MemoryAccount.Caller;

        /// <summary>Whether there is room for as many bytes again as the copies hold.</summary>
        internal bool HasRoom => _room is null || _room.HasRoomFor(Atomic.Read(ref _bytes));

        /// <summary>Counts <paramref name="copy"/>, just made, by the blocks its arena holds.</summary>
        internal void Hold(RecordBatch copy) => Atomic.Add(ref _bytes, copy.Arena.HeldBytes(out _));

        /// <summary>The copies <paramref name="rows"/> of an object, all made, wait for the consumer.</summary>
        internal void Waits(List<RecordBatch> rows)
        {
            lock (_gate)
            {
                _waiting.Add(rows);
            }
        }

        /// <summary>The consumer comes to the copies <paramref name="rows"/>, its own to release from now on; false when they were let go of.</summary>
        internal bool TryTake(List<RecordBatch> rows)
        {
            lock (_gate)
            {
                return _waiting.Remove(rows);
            }
        }

        /// <summary>Lets <paramref name="copy"/> go, and its bytes; nothing for one already let go.</summary>
        internal void Release(RecordBatch copy)
        {
            lock (_gate)
            {
                if (!copy.IsDisposed)
                {
                    Atomic.Add(ref _bytes, -copy.Arena.HeldBytes(out _));
                    copy.Dispose();
                }
            }
        }

        public void Dispose() => _room?.Dispose();

        /// <summary>Lets go of the copies the consumer did not come to, on any flow.</summary>
        private void LetGo()
        {
            List<RecordBatch>[] left;
            lock (_gate)
            {
                left = [.. _waiting];
                _waiting.Clear();
            }

            foreach (List<RecordBatch> rows in left)
            {
                foreach (RecordBatch copy in rows)
                {
                    Release(copy);
                }
            }
        }
    }

    /// <summary>
    /// The rows an object's lookup found, the scan's filter kept, as the dataset's; the object's rows as any other's when its
    /// index could not say (<paramref name="found"/> null). The batches stay the lookup's, which the scan lets go.
    /// </summary>
    private async IAsyncEnumerable<RecordBatch> FoundAsync(
        PositionedObject held, List<RecordBatch>? found, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (found is null)
        {
            await foreach (RecordBatch batch in RowsAsync(held, 1, cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }

            yield break;
        }

        if (_metrics is { } metrics)
        {
            lock (metrics)
            {
                metrics.ObjectsLookedUp++;
            }
        }

        RecordBatch? view = null;
        try
        {
            foreach (RecordBatch batch in found)
            {
                if (_filter is { } filter)
                {
                    SelectBy(batch, filter);
                }

                if (batch.SelectedRows > 0)
                {
                    yield return InDataset(batch, held.FirstRow, ref view);
                }
            }
        }
        finally
        {
            view?.Dispose();
        }
    }

    /// <summary>
    /// The geometry of the chunks of the columns the scan reads of the object <paramref name="held"/>, open as
    /// <paramref name="file"/> (spec C, 2.1): what its scans of a part of its rows read the granules of that part by, its marks
    /// read once per object and scan, before the first such scan: those <paramref name="marks"/> brings, read beside the
    /// open, or through the file, whose tail serves them. Null when the object keeps none, or when it is so small that
    /// a request reads it whole for what one costs at the store's profile (spec C, 6): its granules could spare no request.
    /// A count reads the filter's columns alone, and their marks alone (<paramref name="judged"/>).
    /// </summary>
    private async ValueTask GeometryAsync(
        VortexFile file, PositionedObject held, Task<Indexes.ColumnMarks?[]>? marks, CancellationToken cancellationToken, bool judged = false)
    {
        // A copy written again in memory has chunks of its own, which the object's marks do not describe. The question's
        // scans that hold the file share the geometry one of them read.
        if (!WantsGeometry(held) || Copied(held.Entry.Uid) || Reads.TryGetGeometry(file, out _))
        {
            return;
        }

        Reads.KeepGeometry(file, await ChunksAsync(file, held, judged ? FieldsJudged() : FieldsRead(), marks, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// The geometry of the chunks of every column of the object <paramref name="held"/>, open as <paramref name="file"/>, for a
    /// change that reads a few of its granules (<see cref="GranulesOf"/>); null where <see cref="GeometryAsync"/> reads none.
    /// </summary>
    internal async ValueTask<Indexes.GranuleGeometry?> EveryChunkAsync(VortexFile file, PositionedObject held, CancellationToken cancellationToken)
    {
        if (!WantsGeometry(held) || Copied(held.Entry.Uid) || _version.Schema.DType.IsDefault)
        {
            return null;
        }

        int[] fields = [.. System.Linq.Enumerable.Range(0, _version.Schema.DType.FieldCount)];
        return await ChunksAsync(file, held, fields, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The geometry of the chunks of <paramref name="fields"/> of the object <paramref name="held"/>, by their marks; null over another version's columns.</summary>
    private async ValueTask<Indexes.GranuleGeometry?> ChunksAsync(
        VortexFile file, PositionedObject held, int[] fields, Task<Indexes.ColumnMarks?[]>? marks, CancellationToken cancellationToken)
    {
        Indexes.ColumnMarks?[] read = await (marks ?? _dataset.ReadMarksAsync(held.Entry, fields, cancellationToken, file).AsTask()).ConfigureAwait(false);
        Indexes.ColumnMarks?[] byField = new Indexes.ColumnMarks?[_version.Schema.DType.IsDefault ? 0 : _version.Schema.DType.FieldCount];
        for (int i = 0; i < fields.Length; i++)
        {
            byField[fields[i]] = read[i];
        }

        return ColumnsOfFile(file, held.Entry) ? Indexes.GranuleGeometry.Of(file.LayoutTree, byField, _version.Costs.Profile.RequestBytes) : null;
    }

    /// <summary>
    /// Whether the marks of the columns the scan reads of the object <paramref name="held"/> lie in the tail an open of it
    /// reads (<see cref="PathCosts.InOpen"/>): the open's tail serves them.
    /// </summary>
    private bool MarksInOpenTail(in PositionedObject held)
    {
        IReadOnlyList<Indexes.IndexSegment> marks = held.Entry.Contents!.Marks;
        foreach (int field in FieldsRead())
        {
            if (field < marks.Count && !PathCosts.InOpen(held.Entry, marks[field]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a read of the object <paramref name="held"/> may read parts of its chunks by their granules: one that keeps
    /// its marks and is larger than what a request is worth at the store's profile.
    /// </summary>
    private bool WantsGeometry(in PositionedObject held) =>
        held.Entry.Contents is { Marks.Count: > 0 } && held.Entry.Bytes > _version.Costs.Profile.RequestBytes;

    /// <summary>The granules of <paramref name="held"/> a part reads alone (<see cref="_unsettled"/>); null for every one.</summary>
    private ulong[]? UnsettledOf(in PositionedObject held) =>
        _unsettled is { } only && only.Uid == held.Entry.Uid ? only.Granules : null;

    /// <summary>
    /// The blocks of <paramref name="file"/>'s pruning that <paramref name="granules"/> keeps, a bit a granule: null when the
    /// granules are not its blocks, which the scan then prunes alone.
    /// </summary>
    private static Compute.BlockMask? Masked(VortexFile file, ulong[] granules)
    {
        LayoutTree tree = file.LayoutTree;
        Compute.BlockMask mask = new Compute.BlockMask(tree.Root.RowCount, Scanning.SplitPlan.NaturalBatchRows(tree));
        if ((mask.BlockCount + 63) / 64 != granules.Length)
        {
            return null;
        }

        mask.Keep(granules);
        return mask;
    }

    /// <summary>Whether <paramref name="file"/> holds the version's own columns in their places, which the marks name by place.</summary>
    private bool ColumnsOfFile(VortexFile file, ObjectEntry entry) => _version.Schema.ColumnsOf(file.DType, entry.Key) is null;

    /// <summary>
    /// The geometry <see cref="GeometryAsync"/> read for the object open as <paramref name="file"/>, which the question keeps
    /// while a lease holds the object; null before, or for none.
    /// </summary>
    private Indexes.GranuleGeometry? GeometryOf(VortexFile file) =>
        Reads.TryGetGeometry(file, out Indexes.GranuleGeometry? geometry) ? geometry : null;

    /// <summary>
    /// One object's rows as the dataset's, its lease held until the last is read: the one <paramref name="opened"/> rents, taken
    /// over from the scan's opener by the caller, or one of its own.
    /// </summary>
    private async IAsyncEnumerable<RecordBatch> RowsAsync(
        PositionedObject held, int open, [EnumeratorCancellation] CancellationToken cancellationToken, Task<ObjectLease>? opened = null)
    {
        // The marks of the columns read, beside the object's open, when a read of a part of it may ask them (under a filter,
        // a take, the granules of the key's index or a range of the scan) and the tail the open reads does not hold them all;
        // that tail serves them otherwise, once the object is open.
        Task<Indexes.ColumnMarks?[]>? marks = WantsGeometry(held)
            && (_filter is not null || _take is not null || held.Granules is not null || Covered(held) < held.Entry.Rows)
            && !MarksInOpenTail(held)
            ? _dataset.ReadMarksAsync(held.Entry, FieldsRead(), cancellationToken).AsTask()
            : null;
        try
        {
            await foreach (RecordBatch batch in OpenedRowsAsync(held, open, marks, opened, cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }
        }
        finally
        {
            if (marks is not null)
            {
                await ((Task)marks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>One object's rows as the dataset's, its lease held until the last is read, the marks of its columns on their way.</summary>
    private async IAsyncEnumerable<RecordBatch> OpenedRowsAsync(
        PositionedObject held, int open, Task<Indexes.ColumnMarks?[]>? marks, Task<ObjectLease>? opened,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ObjectLease lease = await RentAsync(held, cancellationToken, rows: true, opened).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            RecordOpen(lease, open);
            ObjectColumns? columns = ColumnsOf(lease, held.Entry);
            if (_settles is { } plan && columns is null && _take is null && MaySettle(held)
                && await SettlingOfAsync(lease.File, held, plan, cancellationToken).ConfigureAwait(false) is { } settling)
            {
                // The rows between the settled blocks, each run of them a part of the object: the granules of the run alone.
                await GeometryAsync(lease.File, held, marks, cancellationToken).ConfigureAwait(false);
                await foreach (RecordBatch batch in SettledAsync(lease.File, held, settling, cancellationToken).ConfigureAwait(false))
                {
                    yield return batch;
                }

                yield break;
            }

            if (columns is null && !held.Entry.HasDeletions && _take is null && _filter is { } asked)
            {
                // Under a filter, an object of the version's columns with no row marked: its rows from the granules a kept row
                // may lie in, in one pass or two (spec D, 4 and 5).
                await foreach (RecordBatch batch in FilteredAsync(lease.File, held, asked, marks, cancellationToken).ConfigureAwait(false))
                {
                    yield return batch;
                }

                yield break;
            }

            if (columns is null && (_take is not null || held.Granules is not null || Covered(held) < held.Entry.Rows))
            {
                // A part of the object, by the places of its rows, the granules its key's index keeps, or the scan's range:
                // the bytes of those granules alone.
                await GeometryAsync(lease.File, held, marks, cancellationToken).ConfigureAwait(false);
            }

            if (columns is null && !held.Entry.HasDeletions)
            {
                // The object's own scan, which every object of the version's schema with no row marked is read by, rebased
                // into one view for the whole object.
                RecordBatch? view = null;
                ScanBuilder scan = Of(lease.File, held).WithGranules(GeometryOf(lease.File));
                if (UnsettledOf(held) is { } only)
                {
                    scan = scan.WithGranuleMask(Masked(lease.File, only)
                        ?? throw new InvalidOperationException($"The granules of '{held.Entry.Key}' its statistics leave are not the blocks of its scan."));
                }

                await foreach (RecordBatch batch in ReadsAhead(scan).ExecuteAsync()
                    .WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    yield return InDataset(batch, held.FirstRow, ref view);
                }

                yield break;
            }

            if (BatchesOfAsync(lease.File, held, PartOf(columns, _mask), held.FirstRow, _options.Compact, cancellationToken) is { } batches)
            {
                await foreach (RecordBatch batch in batches.ConfigureAwait(false))
                {
                    yield return batch;
                }
            }
        }
    }

    /// <summary>
    /// Whether the blocks of the object <paramref name="held"/> may settle under the scan's filter: there is none, or it reads
    /// the key's first column alone and the object's summaries prove it true over every row. Under a filter on another column
    /// a block is rarely kept whole, and the proof of each, the zone maps of the columns it reads, is not worth asking.
    /// </summary>
    private bool MaySettle(in PositionedObject held)
    {
        if (_filter is not { } filter)
        {
            return true;
        }

        if (!_wholeKnown)
        {
            // The key's first column as it is, which a partition may lead, under the version this scan reads.
            SummaryPruner pruner = new SummaryPruner(filter);
            string? leading = _version.Schema.ObjectOrder?.Paths[0];
            bool alone = leading is not null && pruner.ReadsColumns;
            foreach (string path in pruner.Paths)
            {
                alone &= string.Equals(path, leading, StringComparison.Ordinal);
            }

            _whole = alone ? pruner : null;
            _wholeKnown = true;
        }

        return _whole is { } whole && whole.MustMatch(held.Entry.Summaries.Columns, held.Entry.PhysicalRows);
    }

    /// <summary>
    /// The blocks of the object <paramref name="held"/>, within the rows the scan reads of it, that its zone maps settle for
    /// <paramref name="plan"/>, those no delete marked a row of; null when none does. The filter, which the object's summaries
    /// prove true over its rows (<see cref="MaySettle"/>), keeps every block whole.
    /// </summary>
    private ValueTask<ZoneSettling?> SettlingOfAsync(VortexFile file, PositionedObject held, AggregationPlan plan, CancellationToken cancellationToken)
    {
        (long lower, long upper) = PhysicalRange(held);
        return ZoneSettling.PlanObjectAsync(
            file, new RowRange(lower, upper), filter: null, _indexes, plan, held.Entry.HasDeletions ? held.Entry.Deletions : null, _counters, cancellationToken);
    }

    /// <summary>
    /// The rows of the object <paramref name="held"/>, the blocks <paramref name="settling"/> settles in place of theirs: one
    /// read of the others as the object's own, its marked rows left out, its pruning starting from them (spec D, 4.3), and
    /// each settled block, which holds none, folded as a block of as many rows of its zones' bounds at its place among the
    /// dataset's rows.
    /// </summary>
    private async IAsyncEnumerable<RecordBatch> SettledAsync(
        VortexFile file, PositionedObject held, ZoneSettling settling, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // In the question's memory, which ends with it: the scratch is let go with the walk.
        ZoneSettling.Scratch scratch = settling.NewScratch(MadeAccount);
        DeletionVector deletions = held.Entry.Deletions;
        ScanBuilder? scan = held.Entry.HasDeletions
            ? null
            : Of(file, held).WithPruned(settling.Live).WithMaxBatchRows(BlockBatch(settling.Live)).WithGranules(GeometryOf(file));
        IAsyncEnumerable<RecordBatch> rows = (scan is null ? null : ReadsAhead(scan))?.ExecuteAsync()
            ?? LiveAsync(file, held, _filter, _mask, held.FirstRow, _options.Compact, reshaped: false, cancellationToken, pruned: settling.Live);
        RecordBatch? view = null;
        int block = 0;
        await foreach (RecordBatch read in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            RecordBatch batch = scan is null ? read : InDataset(read, held.FirstRow, ref view);
            for (; block < settling.Count && held.FirstRow + deletions.Logical(settling.Range(block).Start) < batch.StartRow; block++)
            {
                yield return SettledBlock(settling, block, scratch, held.FirstRow, deletions);
            }

            yield return batch;
        }

        for (; block < settling.Count; block++)
        {
            yield return SettledBlock(settling, block, scratch, held.FirstRow, deletions);
        }
    }

    /// <summary>
    /// The rows a batch of a read pruned by <paramref name="live"/> holds at most: a block, so that a split reads no row of a
    /// dead one, or fewer when the scan asks it.
    /// </summary>
    private int BlockBatch(Compute.BlockMask live) =>
        _options.BatchRows > 0 && _options.BatchRows < live.BlockRows ? _options.BatchRows : (int)live.BlockRows;

    /// <summary>The settled block <paramref name="block"/>, folded at its place among the dataset's rows, its object's from <paramref name="firstRow"/>.</summary>
    private RecordBatch SettledBlock(ZoneSettling settling, int block, ZoneSettling.Scratch scratch, long firstRow, DeletionVector deletions)
    {
        if (_metrics is { } metrics)
        {
            lock (metrics)
            {
                metrics.GranulesSettled++;
            }
        }

        return settling.Batch(block, scratch, firstRow + deletions.Logical(settling.Range(block).Start));
    }

    /// <summary>Selects the rows of <paramref name="batch"/> <paramref name="filter"/> holds for.</summary>
    private static void SelectBy(RecordBatch batch, VortexExpr filter) => FilterEvaluator.Select(batch, filter);

    /// <summary>
    /// A file's batch seen as the dataset's rows: row 0 is the object's row <c>StartRow</c>, after
    /// the rows before the object. One view serves the whole stream, bound again per batch, since a
    /// batch is valid until the next one is asked for and a view per batch would be an allocation
    /// per batch.
    /// </summary>
    /// <param name="batch">The file's batch.</param>
    /// <param name="firstRow">The dataset row the object's row 0 is.</param>
    /// <param name="view">The stream's view, made at the first batch that needs one.</param>
    private static RecordBatch InDataset(RecordBatch batch, long firstRow, ref RecordBatch? view)
    {
        if (firstRow == 0)
        {
            return batch;
        }

        if (view is null)
        {
            view = batch.Rebased(firstRow + batch.StartRow);
            return view;
        }

        view.Dispose();
        view.RebindRebased(batch, firstRow + batch.StartRow);
        return view;
    }

    /// <summary>
    /// The rows of the object <paramref name="held"/> that <paramref name="filter"/> keeps, an object of the version's columns
    /// with no row marked, as the dataset's (spec D, 4 and 5). Its scan's pruning starts from the granules a kept row may lie
    /// in: those where the filter's values lie, as the walk found them, and those where it kept one before, its pages. When the
    /// filter's columns are a part of those read, they are read first (<see cref="TwoPassesAsync"/>), then, as the rows they
    /// kept say, the rest for those rows by their places, or the granules that hold them, whole (<see cref="KeptAsync"/>);
    /// otherwise every column at once, from those granules, read alone where the store's profile says it pays (spec D, 4.4).
    /// A filter evaluated over every row of the object notes its pages.
    /// </summary>
    private async IAsyncEnumerable<RecordBatch> FilteredAsync(
        VortexFile file, PositionedObject held, VortexExpr filter, Task<Indexes.ColumnMarks?[]>? marks, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The pages of a sealed dataset's filters say where rows of its plaintext lie: the handle keeps them, the disk none.
        SynopsisCache? cache = _dataset.PlaintextDisk;
        long rows = held.Entry.PhysicalRows;
        long granuleRows = Scanning.SplitPlan.NaturalBatchRows(file.LayoutTree);
        int granules = GranuleCount(rows, granuleRows);
        long blocks = (rows + TwoPhaseReads.BlockRows - 1) / TwoPhaseReads.BlockRows;
        bool whole = Covered(held) == held.Entry.Rows;
        UInt128 predicate = granules > 0 ? PredicateKeyOf(held) : default;
        ulong[]? may = await MayKeepAsync(held, predicate, granules).ConfigureAwait(false);

        // A part that reads the granules its statistics leave reads them alone, and notes nothing: the others hold rows too.
        if (UnsettledOf(held) is { } only)
        {
            may = may is null || may.Length != only.Length ? only : Both(may, only);
            whole = false;
        }

        Compute.BlockMask? granted = may is null ? null : Masked(file, may);
        if (_unsettled is not null && granted is null)
        {
            throw new InvalidOperationException($"The granules of '{held.Entry.Key}' its statistics leave are not the blocks of its scan.");
        }
        await GeometryAsync(file, held, marks, cancellationToken).ConfigureAwait(false);
        RecordBatch? view = null;
        if (granules >= TwoPhaseReads.LeastGranules && await TwoPassesAsync(held, filter, predicate, cancellationToken).ConfigureAwait(false) is { } filtered
            && await KeptAsync(file, held, filter, filtered, granted, granuleRows, cancellationToken).ConfigureAwait(false) is { } first)
        {
            if (whole)
            {
                _dataset.Predicates.Keep(held.Entry.Uid, predicate, first.Granules, granules, first.ByPlaces, cache);
            }

            if (first.Kept == 0)
            {
                yield break;
            }

            // The rest for the rows kept by their places, which reads the granules that hold them alone and decodes only their
            // blocks of 1 024 that do (spec C, 3); or the granules that hold them, whole, the filter judged again.
            ScanBuilder second = first.ByPlaces
                ? Configure(file.ScanBuilder(), null, _mask, canonical: false).Take(first.Rows).WithGranules(GeometryOf(file))
                : Of(file, held).WithGranuleMask(Masked(file, first.Granules)).WithGranules(GeometryOf(file));
            await foreach (RecordBatch batch in ReadsAhead(second).ExecuteAsync().WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return InDataset(batch, held.FirstRow, ref view);
            }

            yield break;
        }

        // Every column at once, from the granules a kept row may lie in.
        ScanBuilder scan = Of(file, held).WithGranuleMask(granted).WithGranules(GeometryOf(file));
        bool notes = whole && predicate != default && !_options.Compact && !_dataset.Predicates.Wide(held.Entry.Uid, predicate);
        ulong[]? noted = notes ? new ulong[(granules + 63) / 64] : null;
        ulong[]? blocked = notes ? new ulong[(blocks + 63) / 64] : null;
        long keptBlocks = 0;
        long selected = 0;
        await foreach (RecordBatch batch in ReadsAhead(scan).ExecuteAsync().WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (noted is not null)
            {
                PredicatePages.Note(batch.SelectionWords, batch.StartRow, batch.RowCount, granuleRows, noted);
                keptBlocks += PredicatePages.Note(batch.SelectionWords, batch.StartRow, batch.RowCount, TwoPhaseReads.BlockRows, blocked!);
            }

            selected += batch.SelectedRows;
            yield return InDataset(batch, held.FirstRow, ref view);
        }

        if (noted is not null)
        {
            _dataset.Predicates.Keep(held.Entry.Uid, predicate, noted, granules, TwoPhaseReads.ByPlaces(keptBlocks, blocks), cache);
        }

        // What a sort key led by each column of the filter would have spared the object, read whole as rows.
        if (whole && granted is null && FilterColumns() is { Count: > 0 } credited)
        {
            _dataset.Advisor.Read(credited, _version.Costs.Rows(held.Entry, FieldsRead()).Bytes, selected, held.Entry.Rows);
        }
    }

    /// <summary>The granules of <paramref name="granuleRows"/> rows that <paramref name="rows"/> rows fill; none when the layout has no such.</summary>
    private static int GranuleCount(long rows, long granuleRows) => granuleRows <= 0 ? 0 : (int)((rows + granuleRows - 1) / granuleRows);

    /// <summary>
    /// The granules of the object <paramref name="held"/> a row the scan's filter keeps may lie in, a bit a granule: where the
    /// filter's values lie, as the walk found them, and where it kept one before, its pages; null when neither says.
    /// </summary>
    private async ValueTask<ulong[]?> MayKeepAsync(PositionedObject held, UInt128 predicate, int granules)
    {
        ulong[]? may = Volatile.Read(ref _narrowed) is { } narrowed && narrowed.TryGetValue(held.Entry.Uid, out ulong[]? located) ? located : null;
        return predicate != default
            && await _dataset.Predicates.OfAsync(held.Entry.Uid, predicate, granules, _dataset.PlaintextDisk).ConfigureAwait(false) is { } pages
            ? may is null || may.Length != pages.Length ? pages : Both(may, pages)
            : may;
    }

    /// <summary>The bytes of an object read along its open at most (<see cref="FirstReadAsync"/>): the scan of a larger one reads the rest ahead itself.</summary>
    private const long FirstBytes = 4 << 20;

    /// <summary>
    /// What a count of the rows the filter keeps reads first of the object <paramref name="held"/>, once open as
    /// <paramref name="lease"/> says: its filter's columns, as <see cref="LiveCountAsync"/> reads them. Null for a take, or an
    /// object of another schema.
    /// </summary>
    private async ValueTask<Scanning.FirstReads?> FirstCountedAsync(PositionedObject held, ObjectLease lease, CancellationToken cancellationToken)
    {
        VortexFile file = lease.File;
        if (_take is not null || _filter is not { } filter || lease.IsCopy || !ColumnsOfFile(file, held.Entry))
        {
            return null;
        }

        lease.HeldBy(Reads);
        await GeometryAsync(file, held, null, cancellationToken, judged: true).ConfigureAwait(false);
        return await Of(file, held, filter, null, canonical: false).WithGranules(GeometryOf(file)).FirstReadsAsync(FirstBytes, terminal: true, extreme: null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// What the extreme of the column <paramref name="path"/> among the rows the filter keeps reads first of the object
    /// <paramref name="held"/>, once open as <paramref name="lease"/> says, as <see cref="ObjectExtremeAsync"/> reads it. Null
    /// for a take, an object with a row marked, or one of another schema.
    /// </summary>
    private async ValueTask<Scanning.FirstReads?> FirstExtremeAsync(PositionedObject held, ObjectLease lease, string path, CancellationToken cancellationToken) =>
        _take is not null || _filter is not { } filter || lease.IsCopy || held.Entry.HasDeletions || !ColumnsOfFile(lease.File, held.Entry)
            ? null
            : await Of(lease.File, held, filter, null, canonical: false).FirstReadsAsync(FirstBytes, terminal: true, extreme: path, cancellationToken)
                .ConfigureAwait(false);

    /// <summary>
    /// What a read of the rows the filter keeps reads first of the object <paramref name="held"/>, once open as
    /// <paramref name="lease"/> says, as <see cref="OpenedRowsAsync"/> reads it: its columns, or its filter's when it is read in
    /// two passes, from the granules a kept row may lie in. Null for a take, an object of another schema, or one whose blocks
    /// may settle, which are not read.
    /// </summary>
    internal async ValueTask<Scanning.FirstReads?> FirstReadAsync(PositionedObject held, ObjectLease lease, CancellationToken cancellationToken)
    {
        VortexFile file = lease.File;
        if (_take is not null || _unsettled is not null || lease.IsCopy || !ColumnsOfFile(file, held.Entry) || (_settles is not null && MaySettle(held)))
        {
            return null;
        }

        lease.HeldBy(Reads);
        FieldMask? mask = _mask;
        Compute.BlockMask? granted = null;
        bool filtered = _filter is not null && !held.Entry.HasDeletions;
        if (filtered)
        {
            int granules = GranuleCount(held.Entry.PhysicalRows, Scanning.SplitPlan.NaturalBatchRows(file.LayoutTree));
            UInt128 predicate = granules > 0 ? PredicateKeyOf(held) : default;
            granted = await MayKeepAsync(held, predicate, granules).ConfigureAwait(false) is { } may ? Masked(file, may) : null;
            if (granules >= TwoPhaseReads.LeastGranules && await TwoPassesAsync(held, _filter!, predicate, cancellationToken).ConfigureAwait(false) is not null)
            {
                mask = FieldMask.Empty;
            }
        }

        if (filtered || held.Granules is not null || Covered(held) < held.Entry.Rows)
        {
            await GeometryAsync(file, held, null, cancellationToken).ConfigureAwait(false);
        }

        return await Of(file, held, _filter, mask, canonical: false).WithGranuleMask(granted).WithGranules(GeometryOf(file))
            .FirstReadsAsync(FirstBytes, terminal: false, extreme: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The granules both <paramref name="left"/> and <paramref name="right"/> keep, a bit a granule.</summary>
    private static ulong[] Both(ulong[] left, ulong[] right)
    {
        ulong[] both = new ulong[left.Length];
        for (int i = 0; i < both.Length; i++)
        {
            both[i] = left[i] & right[i];
        }

        return both;
    }

    /// <summary>
    /// The columns of <paramref name="filter"/> when the object <paramref name="held"/> is read in two passes (spec D, 5): a
    /// filter on top-level columns alone, which reads a part of the columns the scan reads, over an object that keeps the
    /// geometry of its granules; null to read it in one. What its first pass keeps decides the second (<see cref="KeptAsync"/>).
    /// The sheets of its columns, those the walk read, which the handle keeps, rule the object out when they say it keeps rows
    /// in half its blocks or more (<see cref="TwoPhaseReads"/>), and so does the filter noted wide there before
    /// (<see cref="PredicatePages"/>).
    /// </summary>
    private async ValueTask<FieldMask?> TwoPassesAsync(PositionedObject held, VortexExpr filter, UInt128 predicate, CancellationToken cancellationToken)
    {
        DType schema = _version.Schema.DType;
        if (!_summaries || held.Entry.Contents is not { Marks.Count: > 0 } contents || schema.IsDefault
            || (predicate != default && _dataset.Predicates.Wide(held.Entry.Uid, predicate)))
        {
            return null;
        }

        // The scan's own filter's columns are its pruner's, made once; another filter's are collected here.
        List<int> fields = [];
        IReadOnlyList<string> paths = ReferenceEquals(filter, _filter) && Pruner() is { } own ? own.Paths : new SummaryPruner(filter).Paths;
        foreach (string path in paths)
        {
            if (path.Contains('.', StringComparison.Ordinal) || schema.IndexOfField(path) is not (int field and >= 0))
            {
                return null;
            }

            if (!fields.Contains(field))
            {
                fields.Add(field);
            }
        }

        if (fields.Count == 0 || !ReadsBesides(fields))
        {
            return null;
        }

        // The rows the filter is expected to keep, by the sheets of the columns it asks values of and by the object's summaries
        // for a window on a number: in half its blocks or more, or so many that the reads of the second pass join into the
        // columns whole at the store's profile, the object is read in one pass, its filter's columns once.
        List<int> asked = [];
        Indexes.ColumnSheet?[] sheets = [];
        if (contents.Sheets.Count > 0 && SheetPruning.Asks(filter, schema))
        {
            asked = SheetPruning.Columns(filter, schema);
            sheets = await _dataset.ReadSheetsAsync(held.Entry, asked, cancellationToken).ConfigureAwait(false);
        }

        long blocks = (held.Entry.PhysicalRows + TwoPhaseReads.BlockRows - 1) / TwoPhaseReads.BlockRows;
        if (TwoPhaseReads.ExpectedRows(
                filter, schema, field => asked.IndexOf(field) is int at and >= 0 ? sheets[at] : null, held.Summaries(_version.Schema).Columns,
                held.Entry.PhysicalRows) is long rows
            && !TwoPhaseReads.Spares(rows, blocks, WidestBesides(held, fields), _version.Costs.Profile.JoinedGap))
        {
            return null;
        }

        return FieldMasks.Of(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(fields));
    }

    /// <summary>Whether the scan reads a column besides <paramref name="fields"/>.</summary>
    private bool ReadsBesides(List<int> fields)
    {
        DType schema = _version.Schema.DType;
        int read = _mask is { } mask ? mask.SelectedCount(schema.FieldCount) : schema.FieldCount;
        for (int i = 0; i < read; i++)
        {
            if (!fields.Contains(_mask is { } selected ? selected.SelectedField(i) : i))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// What the first of two passes kept (<see cref="KeptAsync"/>): its rows, the granules that hold one, a bit a granule,
    /// whether the second reads them by their places, and then their places in the file.
    /// </summary>
    private readonly record struct FirstPass(long Kept, ulong[] Granules, bool ByPlaces, long[] Rows);

    /// <summary>
    /// The keys a first pass reads the variant columns of <paramref name="filter"/> through: those the filter names alone
    /// (<see cref="Indexes.VariantKeyReads.Of"/>), worked out once for the filter the objects share.
    /// </summary>
    private IReadOnlyDictionary<string, string[]>? FilterKeys(VortexExpr filter)
    {
        if (Volatile.Read(ref _filterKeys) is { } known && ReferenceEquals(known.Filter, filter))
        {
            return known.Keys;
        }

        IReadOnlyDictionary<string, string[]>? keys = Indexes.VariantKeyReads.Of([], filter);
        Volatile.Write(ref _filterKeys, new KeysOf(filter, keys));
        return keys;
    }

    private KeysOf? _filterKeys;

    /// <summary>A filter and the keys its first pass reads its variant columns through.</summary>
    private sealed record KeysOf(VortexExpr Filter, IReadOnlyDictionary<string, string[]>? Keys);

    /// <summary>
    /// The first of two passes over the object <paramref name="held"/> (spec D, 5): its columns <paramref name="filtered"/>
    /// alone, from the granules <paramref name="granted"/> leaves, what <paramref name="filter"/> keeps: the granules of
    /// <paramref name="granuleRows"/> rows that hold a row it kept, and, while the rows kept are no more than the object's
    /// blocks of 1 024, their places. The second pass reads them by their places when the blocks that hold one are fewer than
    /// half the object's (<see cref="TwoPhaseReads.ByPlaces"/>); otherwise the granules that hold one. Null, the first pass
    /// given up, once they are half its blocks or more and more than half its granules: the second pass would read most of
    /// the object again, which one pass reads once. With no granule granted, it reads a first part of the object, its first
    /// thirty-second and 64 blocks at least, to where the chunks of the filter's columns next start, then the rest: a part
    /// that says so gives it up, its reads that part's alone, and no chunk is read by both.
    /// </summary>
    private async ValueTask<FirstPass?> KeptAsync(
        VortexFile file, PositionedObject held, VortexExpr filter, FieldMask filtered, Compute.BlockMask? granted, long granuleRows,
        CancellationToken cancellationToken)
    {
        long rows = held.Entry.PhysicalRows;
        int granules = (int)((rows + granuleRows - 1) / granuleRows);
        long blocks = (rows + TwoPhaseReads.BlockRows - 1) / TwoPhaseReads.BlockRows;
        ulong[] granuleBits = new ulong[(granules + 63) / 64];
        ulong[] blockBits = new ulong[(blocks + 63) / 64];
        Block<long> places = default;
        int count = 0;
        bool placed = true;
        long kept = 0;
        int keptGranules = 0;
        long keptBlocks = 0;

        // The rows the scan reads of the object, and the first part, whole granules, read before the rest.
        (long lower, long upper) = PhysicalRange(held);
        if (held.Granules is { } part)
        {
            (lower, upper) = (Math.Max(lower, part.Start), Math.Min(upper, part.End));
        }

        // The widest column the second pass reads, which the gap between its kept rows is judged in at the store's profile.
        int joined = _version.Costs.Profile.JoinedGap;
        long widest = WidestBesides(held, Fields(filtered));

        // The first part ends where a chunk of each of the filter's columns starts, the first past the sample, so that no
        // chunk is read by both parts; with none before half the rows, the object is read in one part.
        long sample = Math.Max(64, blocks / 32) * TwoPhaseReads.BlockRows;
        sample = (sample + granuleRows - 1) / granuleRows * granuleRows;
        long cut = granted is null && upper - lower > 2 * sample ? FirstStart(file, new RowRange(lower, upper), lower + sample, filtered) : -1;
        RowRange[] parts = cut > 0 && cut - lower <= (upper - lower) / 2
            ? [new RowRange(lower, cut), new RowRange(cut, upper)]
            : [new RowRange(lower, upper)];

        // The pass reads the filter's columns alone, so a variant of them through the keys the filter names, where the
        // projection may read it whole: put back together row by row, a user's records over a week of log records spent
        // three quarters of their cycles there. It delivers none of them: the rows it keeps are all it says, which an
        // encoding that answers the filter gives with no value decoded.
        IReadOnlyDictionary<string, string[]>? keys = FilterKeys(filter);
        try
        {
            for (int p = 0; p < parts.Length; p++)
            {
                ScanBuilder scan = Of(file, held, filter, FieldMask.Empty, canonical: false, within: parts[p])
                    .WithCompaction(false).WithGranuleMask(granted).WithGranules(GeometryOf(file)).WithVariantKeys(keys);
                await foreach (RecordBatch batch in scan.ExecuteAsync().WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    ReadOnlySpan<ulong> words = batch.SelectionWords;
                    keptGranules += PredicatePages.Note(words, batch.StartRow, batch.RowCount, granuleRows, granuleBits);
                    keptBlocks += PredicatePages.Note(words, batch.StartRow, batch.RowCount, TwoPhaseReads.BlockRows, blockBits);
                    kept += batch.SelectedRows;
                    placed &= kept <= blocks;
                    if (placed && batch.SelectedRows > 0)
                    {
                        if (kept > places.Length)
                        {
                            // Rented at the first kept row, for an object that keeps one, and grown from the pool.
                            Blocks.Grow(ref places, (int)Math.Min(blocks, Math.Max(Math.Max(places.Length * 2L, 1_024), kept)));
                        }

                        count = Append(words, batch.StartRow, batch.RowCount, places, count);
                    }

                    if (!TwoPhaseReads.Spares(keptBlocks, blocks, widest, joined) && (joined > 0 || keptGranules * 2L > granules))
                    {
                        return null;
                    }
                }

                // The first part, read whole, says what the rest would.
                if (p == 0 && parts.Length > 1
                    && !TwoPhaseReads.ByPlaces(keptBlocks, parts[0].Length / TwoPhaseReads.BlockRows) && keptGranules * 2L > parts[0].Length / granuleRows)
                {
                    return null;
                }
            }

            bool byPlaces = placed && TwoPhaseReads.ByPlaces(keptBlocks, blocks);
            return new FirstPass(kept, granuleBits, byPlaces, byPlaces ? places.AsSpan(0, count).ToArray() : []);
        }
        finally
        {
            Blocks.Return(places);
        }
    }

    /// <summary>The bytes of the widest column the scan reads of the object <paramref name="held"/> besides <paramref name="fields"/>, as its table of contents says.</summary>
    private long WidestBesides(in PositionedObject held, List<int> fields)
    {
        IReadOnlyList<long> bytes = held.Entry.Contents!.ColumnBytes;
        long widest = 0;
        foreach (int field in FieldsRead())
        {
            widest = !fields.Contains(field) && field < bytes.Count ? Math.Max(widest, bytes[field]) : widest;
        }

        return widest;
    }

    /// <summary>The top-level columns <paramref name="mask"/> names.</summary>
    private List<int> Fields(in FieldMask mask)
    {
        int count = mask.SelectedCount(_version.Schema.DType.FieldCount);
        List<int> fields = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            fields.Add(mask.SelectedField(i));
        }

        return fields;
    }

    /// <summary>The first row at or past <paramref name="at"/> inside <paramref name="rows"/> where a chunk of each column of <paramref name="mask"/> starts; -1 for none.</summary>
    private static long FirstStart(VortexFile file, RowRange rows, long at, FieldMask mask)
    {
        foreach (long start in Scanning.SplitPlan.CommonStarts(file.LayoutTree, rows, in mask))
        {
            if (start >= at)
            {
                return start;
            }
        }

        return -1;
    }

    /// <summary>
    /// Appends to <paramref name="into"/> from <paramref name="at"/> the places of the rows <paramref name="selection"/> keeps of
    /// the batch of <paramref name="rows"/> rows from row <paramref name="start"/>, every row when it is empty; where it ends.
    /// </summary>
    private static int Append(ReadOnlySpan<ulong> selection, long start, int rows, Span<long> into, int at)
    {
        if (selection.IsEmpty)
        {
            for (int row = 0; row < rows; row++)
            {
                into[at++] = start + row;
            }

            return at;
        }

        for (int w = 0; w < selection.Length; w++)
        {
            ulong bits = selection[w];
            while (bits != 0)
            {
                into[at++] = start + (w << 6) + System.Numerics.BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
            }
        }

        return at;
    }

    private void RecordOpen(ObjectLease lease, int open = 1)
    {
        if (_metrics is { } metrics)
        {
            // A lookup's scan opens the objects it reads as rows several at once.
            lock (metrics)
            {
                metrics.ObjectsOpened++;
                metrics.Cursors = Math.Max(metrics.Cursors, open);
                if (lease.WasCached)
                {
                    metrics.CacheHits++;
                }
            }
        }
    }

    private void RecordCounted()
    {
        if (_metrics is { } metrics)
        {
            // The paths of a window answer several objects at once.
            lock (metrics)
            {
                metrics.ObjectsCounted++;
            }
        }
    }

    private void RecordSkipped()
    {
        if (_metrics is { } metrics)
        {
            // An extreme's lanes judge objects at once.
            lock (metrics)
            {
                metrics.ObjectsSkipped++;
            }
        }
    }

    /// <summary>The scan's degree of parallelism: its options' when they set one, the session's otherwise.</summary>
    private int ScanDegree => _dataset.Session.DegreeOf(_options.DegreeOfParallelism);

    /// <summary>
    /// Whether objects are answered side by side, a lane each (<see cref="FanOutAsync"/>): an object's scan then runs on its
    /// one lane, where its count on the scan's degree would have put that many lanes under each of the degree's objects.
    /// </summary>
    private bool _fannedOut;

    /// <summary>
    /// How an object answers for the version's columns: null when it holds exactly them, the case of
    /// every object written since the schema last changed, whose own scan then serves unchanged.
    /// </summary>
    private ObjectColumns? ColumnsOf(ObjectLease lease, ObjectEntry entry) => _version.Schema.ColumnsOf(lease.File.DType, entry.Key);

    /// <summary>
    /// An object's part of this read of the columns <paramref name="mask"/> names: what the filter is
    /// for it, from <paramref name="columns"/> for an object of an earlier schema, and for one of the
    /// version's own the filter whole, which its scan takes as it is. What an object was written under
    /// is settled here, once, and every terminal goes by the filter's fate alone.
    /// </summary>
    private ObjectPart PartOf(ObjectColumns? columns, FieldMask? mask)
    {
        if (columns is null)
        {
            return new ObjectPart(_filter is null ? FilterFate.Every : FilterFate.Pushed, _filter, mask, null);
        }

        ObjectReadPlan read = columns.Read(_filter, mask ?? FieldMask.All);
        return new ObjectPart(read.Fate, read.Pushed, read.Shape.Source, read);
    }

    /// <summary>The object's own scan for its part of the read: the filter it takes and the fields it reads, decoded whole when its batches are to be reshaped.</summary>
    private ScanBuilder ScanOf(VortexFile file, PositionedObject held, in ObjectPart part) =>
        Of(file, held, part.Pushed, part.Source, canonical: part.Mapped is not null);

    /// <summary>
    /// The batches of an object that its own scan alone does not read as the version's rows, one of an
    /// earlier schema or one with rows marked, counted from <paramref name="baseRow"/>; null when the
    /// filter can keep no row of it. The one place where the steps compose, in this order whatever
    /// reads the batches: the object's scan, its marked rows taken out or deselected, the batches
    /// reshaped to the version's columns, and the filter evaluated on them where it could not go to
    /// the scan.
    /// </summary>
    private IAsyncEnumerable<RecordBatch>? BatchesOfAsync(
        VortexFile file, PositionedObject held, in ObjectPart part, long baseRow, bool compact, CancellationToken cancellationToken)
    {
        if (part.Fate == FilterFate.None)
        {
            return null;
        }

        return part.Mapped is { } read
            ? ReshapedAsync(file, held, read, baseRow, compact, cancellationToken)
            : LiveAsync(file, held, part.Pushed, part.Source, baseRow, compact, reshaped: false, cancellationToken);
    }

    /// <summary>An object of another schema read as the version's: its own scan, each batch reshaped and counted from <paramref name="baseRow"/>.</summary>
    private IAsyncEnumerable<RecordBatch> ReshapedAsync(
        VortexFile file, PositionedObject held, ObjectReadPlan read, long baseRow, bool compact, CancellationToken cancellationToken) =>
        ObjectColumns.ReshapeAsync(
            held.Entry.HasDeletions
                ? LiveAsync(file, held, read.Pushed, read.Shape.Source, 0, compact && read.Evaluated is null, reshaped: true, cancellationToken)
                : Of(file, held, read.Pushed, read.Shape.Source, canonical: true).ExecuteAsync(),
            read.Shape,
            read.Evaluated,
            baseRow,
            compact,
            cancellationToken);

    /// <summary>The file's own scan, carrying this builder's filter, projection, options and the rows that fall in this object.</summary>
    private ScanBuilder Of(VortexFile file, PositionedObject held) => Of(file, held, _filter, _mask, canonical: false);

    /// <summary>
    /// An object's part of a read, whatever schema it was written under: what the filter is for it,
    /// the filter its own scan takes, the fields that scan reads, and how its batches become the
    /// version's rows; none for an object of the version's own columns, whose batches already are.
    /// </summary>
    private readonly record struct ObjectPart(FilterFate Fate, VortexExpr? Pushed, FieldMask? Source, ObjectReadPlan? Mapped);

    /// <summary>
    /// The file's own scan under <paramref name="filter"/> and <paramref name="mask"/>, with this
    /// builder's options and the rows that fall in this object, within <paramref name="within"/> of
    /// the file's when it is given; with <paramref name="canonical"/>, every column decoded, which the
    /// reshaping of another schema's batches takes.
    /// </summary>
    private ScanBuilder Of(VortexFile file, PositionedObject held, VortexExpr? filter, FieldMask? mask, bool canonical, RowRange? within = null)
    {
        ScanBuilder scan = Configure(file.ScanBuilder(), filter, mask, canonical);
        DeletionVector deletions = held.Entry.Deletions;
        if (_take is { } take)
        {
            // A row taken by its place among the dataset's live rows is at that place among the
            // object's live rows, which the deleted rows before it push further on.
            (int first, int count) = TakenBy(held);
            ReadOnlySpan<long> taken = take.Span;
            long[] local = new long[count];
            for (int i = 0; i < count; i++)
            {
                local[i] = deletions.Physical(taken[first + i] - held.FirstRow);
            }

            // The object's list is its scan's alone, ascending as the dataset's is: read where it lies.
            return scan.TakeHeld(local).WithGranules(GeometryOf(file));
        }

        // The range is the dataset's; the file's is the part of it that falls inside this object, and inside its part.
        (long lower, long upper) = PhysicalRange(held);
        if (held.Granules is { } part)
        {
            lower = Math.Max(lower, part.Start);
            upper = Math.Min(upper, part.End);
        }

        if (within is { } inside)
        {
            lower = Math.Max(lower, inside.Start);
            upper = Math.Min(upper, inside.End);
        }

        if (lower > 0 || upper < held.Entry.PhysicalRows)
        {
            // A part of the object: the granules of the part alone, where its geometry is known (spec C, 2).
            scan.Rows(new RowRange(lower, Math.Max(upper, lower))).WithGranules(GeometryOf(file));
        }

        return scan;
    }

    /// <summary>
    /// The part of the scan's range inside an object, at the object's own positions: the range
    /// counts live rows, and the deleted rows before and inside it push it further on.
    /// </summary>
    private (long Lower, long Upper) PhysicalRange(in PositionedObject held)
    {
        long lower = Math.Max(_from - held.FirstRow, 0);
        long upper = _to == long.MaxValue ? held.Entry.Rows : Math.Min(_to - held.FirstRow, held.Entry.Rows);
        DeletionVector deletions = held.Entry.Deletions;
        if (deletions.IsEmpty)
        {
            return (lower, upper);
        }

        long first = deletions.Physical(lower);
        return (first, upper <= lower ? first : deletions.Physical(upper - 1) + 1);
    }

    /// <summary>
    /// An object's rows under <paramref name="filter"/> and <paramref name="mask"/> without the
    /// ones it deleted: its own scan run without compaction, so that the deleted rows can be found
    /// at their places, then taken out, which gathers decoded columns, and the rest numbered from
    /// <paramref name="baseRow"/>. Batches not compacted that nobody reads a place of keep their rows
    /// instead, the deleted ones deselected, and their columns encoded as an object without deletions
    /// delivers them; <paramref name="reshaped"/> decodes every column all the same, for the
    /// reshaping of another schema's batches. With <paramref name="pruned"/>, the blocks it keeps alone, its pruning done.
    /// </summary>
    private IAsyncEnumerable<RecordBatch> LiveAsync(
        VortexFile file, PositionedObject held, VortexExpr? filter, FieldMask? mask, long baseRow, bool compact, bool reshaped, CancellationToken cancellationToken,
        RowRange? within = null, Compute.BlockMask? pruned = null)
    {
        bool deselect = !compact && _positionsUnread;
        ScanBuilder scan = Of(file, held, filter, mask, canonical: reshaped || !deselect, within).WithCompaction(false);
        IAsyncEnumerable<RecordBatch> rows =
            (pruned is null ? scan : scan.WithPruned(pruned).WithMaxBatchRows(BlockBatch(pruned)).WithGranules(GeometryOf(file))).ExecuteAsync();
        return deselect
            ? LiveRows.DeselectedAsync(rows, held.Entry.Deletions, baseRow, cancellationToken)
            : LiveRows.WithoutDeletedAsync(rows, held.Entry.Deletions, compact, baseRow, cancellationToken);
    }

    /// <summary>A file's scan under a filter, a projection and this builder's options.</summary>
    private ScanBuilder Configure(ScanBuilder scan, VortexExpr? filter, FieldMask? projection, bool canonical)
    {
        if (filter is not null)
        {
            scan.Where(filter);
        }

        // An object read in the dataset's own columns reads its variants by keys where its path map
        // allows; one reshaped from an earlier schema reads them whole.
        if (!canonical)
        {
            scan.WithVariantKeys(_variantKeys).WithZoneKeys(_zoneKeys);
        }

        // The question's reads: what its scans read of a variant's directories a filter may refute, and the schema they
        // project, each read or made once; and its work, which every object's scan takes its memory in.
        scan.WithQuestionReads(Reads).WithWork(_work);

        if (projection is { } mask)
        {
            scan.ProjectMask(in mask);
        }

        if (_options.BatchRows > 0)
        {
            scan.WithMaxBatchRows(_options.BatchRows);
        }

        scan.WithPruning(_options.UseStatistics)
            .WithIndexes(_indexes)
            .WithDegreeOfParallelism(_fannedOut ? 1 : Math.Max(ScanDegree, 1))
            .WithPrefetch(_options.Prefetch)
            .WithCompaction(_options.Compact)
            .WithEncodings(!canonical && _keepEncodings, !canonical && _sinkDecodes);
        if (_readAhead > 0)
        {
            scan.WithReadAhead(_readAhead);
        }

        return _counters is { } counters ? scan.WithMetrics(counters) : scan;
    }
}
