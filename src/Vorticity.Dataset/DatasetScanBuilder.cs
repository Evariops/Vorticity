using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Keys;
using Vorticity.Layouts;
using Vorticity.RowEncoding;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Dataset;

/// <summary>
/// What a dataset scan skipped, and how: counters rather than timings, so that a caller can check
/// how few objects were read instead of believing a speed.
/// </summary>
/// <remarks>
/// Every count is added under a lock of the counters themselves: a scan's walk, its lanes, its parts and its lookups count
/// at once, some into the same count. Each is an object's or a granule's, never a row's.
/// </remarks>
internal sealed class DatasetScanCounters
{
    /// <summary>Leaf entries the walk reached.</summary>
    public long ObjectsConsidered { get; internal set; }

    /// <summary>Objects whose own summaries refuted the predicate, so nothing was opened.</summary>
    public long ObjectsSkipped { get; internal set; }

    /// <summary>
    /// The objects whose key range the filter refutes, passed over unopened, and the granules of the objects read that the
    /// key's pruning passed over by their sparse indexes (<see cref="KeyPruning"/>).
    /// </summary>
    public long ObjectsPrunedByKey { get; internal set; }

    /// <summary>The objects a lookup passed over unread, the index of their partition locating none of its values in them (D13).</summary>
    public long ObjectsPassedByPartitionIndex { get; internal set; }

    /// <summary>The granules of the objects read that the key's pruning passed over.</summary>
    public long GranulesPrunedByKey { get; internal set; }

    /// <summary>Objects whose column sheets proved a value the predicate asks for absent, so nothing but the sheets was read.</summary>
    public long ObjectsRefutedBySheets { get; internal set; }

    /// <summary>Objects the scan went to read. <see cref="CacheHits"/> of them cost no open.</summary>
    public long ObjectsOpened { get; internal set; }

    /// <summary>Objects whose rows an identifier's index found, read with no open of the object.</summary>
    public long ObjectsLookedUp { get; internal set; }

    /// <summary>Child pages a node's summaries refuted, each a whole subtree never read.</summary>
    public long SubtreesSkipped { get; internal set; }

    /// <summary>Rents the object cache answered without opening anything.</summary>
    public long CacheHits { get; internal set; }

    /// <summary>The objects an answer took from their entries, without opening them.</summary>
    public long ObjectsCounted { get; internal set; }

    /// <summary>
    /// Objects whose counts answered an aggregation as states; <see cref="StateRows"/> rows of states stood for their rows.
    /// </summary>
    public long ObjectsAnswered { get; internal set; }

    /// <summary>The rows of states the answered objects gave, an entry of their counts each.</summary>
    public long StateRows { get; internal set; }

    /// <summary>Rollups whose totals answered an aggregation as states, each for the objects it covers, which <see cref="ObjectsAnswered"/> counts.</summary>
    public long RollupsAnswered { get; internal set; }

    /// <summary>Granules of objects an aggregation took from their zone maps, their rows not read: granules no delete marked a row of.</summary>
    public long GranulesSettled { get; internal set; }

    /// <summary>
    /// Granules of objects whose columns' statistics over them answered an aggregation as states (<see cref="GranuleAnswer"/>),
    /// their rows not read; <see cref="StateRows"/> counts the rows of states they gave.
    /// </summary>
    public long GranulesAnswered { get; internal set; }

    /// <summary>
    /// The most data objects the scan read at once: one in the tree's order, two once a prefetch
    /// opens the next object ahead, and under <see cref="DatasetScanBuilder.InKeyOrder(string, bool)"/>
    /// the inputs the merge held open.
    /// </summary>
    public int Cursors { get; internal set; }
}

/// <summary>
/// Builds a scan over every object of one version of a dataset: the engine a
/// <see cref="DatasetScanSource"/> compiles the core's scans to. Each object is read by the core's
/// own file scan, carrying the filter, the projection, the rows and the options, and its batches
/// are counted from the object's first row among the dataset's.
/// </summary>
internal sealed partial class DatasetScanBuilder
{
    private readonly VortexDataset _dataset;
    private readonly DatasetSnapshot _version;
    private VortexExpr? _filter;
    private FieldMask? _mask;
    private bool _indexes = true;
    private bool _summaries = true;
    private long _from;
    private long _to = long.MaxValue;
    private bool _rowsSet;

    // The rows taken by index, ascending and distinct: the builder's own copy, or a list whose owner holds it unchanged.
    private ReadOnlyMemory<long>? _take;
    private string[]? _orderPaths;
    private bool _descending;
    private DatasetScanCounters? _metrics;
    private ScanCounters? _counters;
    private ScanOptions _options = ScanOptions.Default;
    private bool _keepEncodings;
    private bool _sinkDecodes;
    private bool _positionsUnread;

    // The filter's lookup of an identifier, worked out the first time an object asks (Lookup).
    private VortexExpr? _lookup;
    private bool _lookupKnown;

    // What an aggregation asks as states in place of rows, which the objects' counts answer where they can (StatesAsync).
    private StateRequest? _states;

    // The aggregation whose blocks each object read as rows settles by its zone maps, where no delete marked a row of them.
    private AggregationPlan? _settles;

    // The proof, by an object's summaries, that the filter keeps the object whole, made once: a filter on the key's first
    // column alone; null for one that reads another column, under which no block settles (MaySettle).
    private SummaryPruner? _whole;
    private bool _wholeKnown;

    // How the objects' counts answer _states, worked out the first time a read asks (Answer); null when they answer none,
    // why then, for an explanation; and so for their granules' statistics.
    private CountsAnswer? _answer;
    private string? _answerDeclined;
    private bool _answerKnown;
    private GranuleAnswer? _granuleAnswer;
    private string? _granuleDeclined;
    private bool _granuleAnswerKnown;

    // The granules of each object a selected row may lie in, a bit a granule, by where its columns' values lie, for the
    // objects whose indexes leave granules out (SheetPruning.KeptAsync); read by the lanes that read the objects. Made at the
    // first such object: a scan that meets none allocates nothing for them.
    private System.Collections.Concurrent.ConcurrentDictionary<UInt128, ulong[]>? _narrowed;
    private Action<PositionedObject, ulong[]>? _narrowing;

    // The granules of one object a part of a scan reads alone, a bit a granule, the others answered by their statistics
    // (StatesAsync): never noted as where the filter's rows lie, since those others hold some.
    private (UInt128 Uid, ulong[] Granules)? _unsettled;

    // Whether the walk counts the objects it considers: not in a part of a scan whose own walk counted them (Part).
    private bool _considers = true;

    internal DatasetScanBuilder(VortexDataset dataset, DatasetSnapshot version)
    {
        _dataset = dataset;
        _version = version;
    }

    /// <summary>Keeps the rows the predicate selects.</summary>
    public DatasetScanBuilder Where(VortexExpr filter)
    {
        _filter = Compute.FunctionFieldExpr.Ranges(filter);
        _pruner = null;
        return this;
    }

    /// <summary>Reads only the columns of <paramref name="mask"/>, which is resolved against the dataset's schema and so fits every object.</summary>
    public DatasetScanBuilder Project(in FieldMask mask)
    {
        _mask = mask;
        _lookupColumns = null;
        return this;
    }

    /// <summary>
    /// Reads only the dataset's rows <c>[from, to)</c>, in the tree's order. Answered through the
    /// tree's row sums, so an object outside the range is neither opened nor counted and a subtree
    /// outside it is never read.
    /// </summary>
    /// <exception cref="InvalidOperationException">The scan is key-ordered, or selects rows by index.</exception>
    public DatasetScanBuilder Rows(long from, long to)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(from);
        ArgumentOutOfRangeException.ThrowIfLessThan(to, from);
        if (_orderPaths is not null || _take is not null)
        {
            throw new InvalidOperationException(
                "A scan selects rows by range, by index or by key order, one of them at a time.");
        }

        _from = from;
        _to = to;
        _rowsSet = true;
        return this;
    }

    /// <summary>
    /// Reads only the dataset's rows at <paramref name="rows"/>, sorted and deduplicated. An object
    /// that holds none of them is neither opened nor counted.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A row is negative, or past the version's rows.</exception>
    /// <exception cref="InvalidOperationException">The scan is key-ordered, or selects a range.</exception>
    public DatasetScanBuilder Take(ReadOnlySpan<long> rows)
    {
        if (_orderPaths is not null || _rowsSet)
        {
            throw new InvalidOperationException(
                "A scan selects rows by range, by index or by key order, one of them at a time.");
        }

        long[] sorted = rows.ToArray();
        Array.Sort(sorted);
        int distinct = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            if (i == 0 || sorted[i] != sorted[distinct - 1])
            {
                sorted[distinct++] = sorted[i];
            }
        }

        if (distinct > 0 && (sorted[0] < 0 || sorted[distinct - 1] >= _version.RowCount))
        {
            long wrong = sorted[0] < 0 ? sorted[0] : sorted[distinct - 1];
            throw new ArgumentOutOfRangeException(
                nameof(rows), wrong, $"Version {_version.Version} of the dataset holds {_version.RowCount} rows.");
        }

        return Taking(sorted.AsMemory(0, distinct));
    }

    /// <summary>
    /// As <see cref="Take(ReadOnlySpan{long})"/>, for rows their owner holds unchanged until the scan ends: a list that
    /// ascends, as the engine's own takes hand it, is read where it lies, neither copied nor sorted again.
    /// </summary>
    internal DatasetScanBuilder TakeHeld(ReadOnlyMemory<long> rows)
    {
        if (_orderPaths is not null || _rowsSet || !RowSelection.Ascends(rows.Span, _version.RowCount))
        {
            return Take(rows.Span);
        }

        return Taking(rows);
    }

    private DatasetScanBuilder Taking(ReadOnlyMemory<long> rows)
    {
        ReadOnlySpan<long> taken = rows.Span;
        _take = rows;
        _from = taken.IsEmpty ? 0 : taken[0];
        _to = taken.IsEmpty ? 0 : taken[^1] + 1;
        return this;
    }

    /// <summary>
    /// Delivers the rows in the key order of a column, across every object the scan reads, equal
    /// keys in the dataset's order. A batch holds a run of one object's rows, or the short runs of
    /// several whose keys interleave, gathered: its <see cref="RecordBatch.StartRow"/> then speaks of its
    /// first run alone, as a batch of a file's read in key order says nothing of its other rows' places.
    /// </summary>
    /// <remarks>
    /// On the sort key an object is opened only once it could hold the next row, so a consumer
    /// that stops after <c>k</c> rows never opens an object whose minimum lies past the k-th key; on
    /// any other column every object the summaries keep may be open at once. A row whose key is null
    /// comes last in both directions, and an object with no source for the column is refused when
    /// the merge reaches it.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The scan selects rows by range or by index.</exception>
    public DatasetScanBuilder InKeyOrder(string path, bool descending = false) => InKeyOrder([path], descending);

    /// <summary>
    /// Delivers the rows in the order of a composite key, the tuple of the given columns in key
    /// order. A row whose tuple holds a null is in no run and is not delivered.
    /// </summary>
    /// <exception cref="InvalidOperationException">The scan selects rows by range or by index.</exception>
    public DatasetScanBuilder InKeyOrder(IReadOnlyList<string> paths, bool descending = false)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            throw new ArgumentException("A key has at least one column.", nameof(paths));
        }

        foreach (string path in paths)
        {
            _ = DatasetKey.Resolve(_version.Schema.DType, path);
        }

        if (_rowsSet || _take is not null)
        {
            throw new InvalidOperationException(
                "A key-ordered scan walks the objects' key sources; it cannot also select rows by range or by index.");
        }

        _orderPaths = [.. paths];
        _descending = descending;
        return this;
    }

    /// <summary>Turns the per-file index chain on or off; the answer is the same either way.</summary>
    public DatasetScanBuilder WithIndexes(bool indexes)
    {
        _indexes = indexes;
        return this;
    }

    /// <summary>
    /// Turns pruning by the node and object summaries on or off. Off, every object is opened and
    /// every subtree read, and the answer must not change.
    /// </summary>
    public DatasetScanBuilder WithSummaries(bool summaries)
    {
        _summaries = summaries;
        return this;
    }

    /// <summary>Records what the walk skipped.</summary>
    public DatasetScanBuilder WithMetrics(DatasetScanCounters metrics)
    {
        _metrics = metrics;
        return this;
    }

    /// <summary>Adds what every object's own scan requests, decodes and delivers to <paramref name="counters"/>.</summary>
    public DatasetScanBuilder WithCounters(ScanCounters counters)
    {
        _counters = counters;
        return this;
    }

    /// <summary>
    /// Says the shape of the question the scan answers (<see cref="LogicalQuery.Shape"/>), which the entry alternative
    /// answers some objects of from their entries alone: a count, whether a row is, an extreme.
    /// </summary>
    internal DatasetScanBuilder WithShape(LogicalShape? shape)
    {
        _shape = shape;
        return this;
    }

    // The shape of the question the scan answers, from its logical plan; null for a read of rows the engine asks itself.
    private LogicalShape? _shape;

    /// <summary>
    /// Answers what the objects' counts can of <paramref name="states"/> as batches of states, and the rest as rows;
    /// null for rows alone.
    /// </summary>
    internal DatasetScanBuilder WithStates(StateRequest? states)
    {
        _states = states;
        return this;
    }

    /// <summary>
    /// Settles, for <paramref name="plan"/>, the blocks of each object it reads as rows whose zone maps answer its keys and
    /// aggregates, and that hold no row a delete marked: each folded as a block of its zones' bounds, its rows not read.
    /// </summary>
    internal DatasetScanBuilder WithSettles(AggregationPlan? plan)
    {
        _settles = plan;
        return this;
    }

    /// <summary>
    /// Makes the scan one of the question <paramref name="source"/> asks, whose lanes share what the question reads once:
    /// the lookup of its partitions' indexes (<see cref="DatasetScanSource.LocatesOf"/>).
    /// </summary>
    internal DatasetScanBuilder OfQuestion(DatasetScanSource source)
    {
        _question = source;
        return this;
    }

    private DatasetScanSource? _question;

    /// <summary>
    /// Has the scan read its rows of <paramref name="objects"/>, every object that holds one and that its filter's summaries
    /// keep, in the order of their rows, as a walk under the same filter found them: it walks the version's trees no more. Said
    /// last, once its rows and its filter are.
    /// </summary>
    internal DatasetScanBuilder Over(ReadOnlyMemory<PositionedObject> objects)
    {
        _over = objects;
        return this;
    }

    // The objects a walk before the scan's found of its rows (Over); null to walk the version's trees.
    private ReadOnlyMemory<PositionedObject>? _over;

    /// <summary>
    /// Makes the scan a step of the question whose memory is <paramref name="memory"/>, its objects' scans counting their
    /// blocks in <paramref name="account"/>: its reads ahead reserve in that memory rather than in one of their own, and its
    /// objects' scans count under that account rather than each under its own. Null for either leaves the scan its own.
    /// </summary>
    internal DatasetScanBuilder OfMemory(QueryMemory? memory, Buffers.MemoryAccount? account)
    {
        _memory = memory;
        _account = account;
        return this;
    }

    // The memory of the question the scan is a step of, and the account its objects' scans count under; null for a scan's own.
    private QueryMemory? _memory;
    private Buffers.MemoryAccount? _account;

    /// <summary>
    /// What the question's scans read of its objects' indexes and their granules' geometry, kept for its other scans while a
    /// lease holds the object (<see cref="RentAsync"/>) and dropped with the last: the question's, or, for a scan asked of no
    /// question, its own, which the parts it cuts share.
    /// </summary>
    private Indexes.QuestionReads Reads => _question?.Reads ?? LazyInitializer.EnsureInitialized(ref _reads);

    private Indexes.QuestionReads? _reads;

    /// <summary>
    /// The lookup of the values <paramref name="filter"/> seeks of <paramref name="columns"/> over the partitions' indexes:
    /// the question's, shared by its lanes, or the scan's own.
    /// </summary>
    private PartitionLocates? LocatesOf(VortexExpr filter, List<int> columns) =>
        _question is { } question ? question.LocatesOf(filter, columns) : PartitionLocates.Of(_dataset, _version, filter, columns);

    /// <summary>The pruning of the key by <paramref name="filter"/>: the question's, which its pieces share, or the scan's own.</summary>
    private KeyPruning? KeyPruningOf(VortexExpr? filter) =>
        _question is { } question ? question.KeyPruningOf(filter) : KeyPruning.Of(_version.Schema, filter);

    /// <summary>The top-level columns the scan's filter reads but the key's first, by name, which a sort key led by it would narrow; found once.</summary>
    private List<string> FilterColumns()
    {
        if (_filterColumns is null)
        {
            string? leading = _version.Schema.ObjectOrder?.Paths[0];
            List<string> columns = [];
            foreach (string path in FilterPaths())
            {
                int dot = path.IndexOf('.', StringComparison.Ordinal);
                string top = dot < 0 ? path : path[..dot];
                if (!string.Equals(top, leading, StringComparison.Ordinal) && _version.Schema.DType.IndexOfField(top) >= 0 && !columns.Contains(top))
                {
                    columns.Add(top);
                }
            }

            // A variant key's read is a value of its own, which a component may read as well.
            if (_filter is { } filter)
            {
                VariantReads reads = new VariantReads(columns);
                ScanBuilder.VisitFields(filter, ref reads);
            }

            columns.Sort(StringComparer.Ordinal);
            _filterColumns = columns;
        }

        return _filterColumns;
    }

    /// <summary>A walk over a filter's columns that keeps the text of each variant key's read it meets.</summary>
    private readonly struct VariantReads(List<string> into) : ScanBuilder.IFieldVisitor
    {
        public bool Visit(FieldExpr field)
        {
            if (field is Compute.VariantFieldExpr variant && !into.Contains(variant.Text))
            {
                into.Add(variant.Text);
            }

            return true;
        }
    }

    private List<string>? _filterColumns;

    /// <summary>The paths the scan's filter reads, none without one; found once.</summary>
    private HashSet<string> FilterPaths()
    {
        if (_filterPaths is null)
        {
            HashSet<string> paths = [];
            _filter?.CollectFields(paths);
            _filterPaths = paths;
        }

        return _filterPaths;
    }

    private HashSet<string>? _filterPaths;

    /// <summary>The top-level columns the scan reads, those its mask selects and those its filter reads, as a mask of the version's; every one without a mask.</summary>
    internal FieldMask ReadMask => _mask is null ? FieldMask.All : FieldMasks.Of(FieldsRead());

    /// <summary>The top-level columns the scan reads, by their places: those its mask selects and those its filter reads, or every one; found once.</summary>
    private int[] FieldsRead()
    {
        if (_fieldsRead is null)
        {
            int count = _version.Schema.DType.IsDefault ? 0 : _version.Schema.DType.FieldCount;
            if (_mask is not { } mask)
            {
                _fieldsRead = [.. System.Linq.Enumerable.Range(0, count)];
                return _fieldsRead;
            }

            Span<bool> read = count <= 256 ? stackalloc bool[count] : new bool[count];
            int total = 0;
            for (int i = 0; i < mask.SelectedCount(count); i++)
            {
                total += Read(read, mask.SelectedField(i));
            }

            foreach (string path in _filter is null ? [] : FilterPaths())
            {
                int dot = path.IndexOf('.', StringComparison.Ordinal);
                total += _version.Schema.DType.IndexOfField(dot < 0 ? path : path[..dot]) is int field and >= 0 ? Read(read, field) : 0;
            }

            int[] fields = new int[total];
            for (int field = 0, at = 0; field < count; field++)
            {
                if (read[field])
                {
                    fields[at++] = field;
                }
            }

            _fieldsRead = fields;
        }

        return _fieldsRead;

        // Marks a column read, 1 the first time.
        static int Read(Span<bool> read, int field)
        {
            int first = read[field] ? 0 : 1;
            read[field] = true;
            return first;
        }
    }

    private int[]? _fieldsRead;

    /// <summary>What keys the scan filter's pages (<see cref="PredicatePages"/>): its canonical text and the version's columns.</summary>
    private UInt128 PredicateKey => _predicateKey ??=
        System.IO.Hashing.XxHash128.HashToUInt128(System.Runtime.InteropServices.MemoryMarshal.AsBytes(ExprText.Format(_filter!).AsSpan()))
        ^ System.IO.Hashing.XxHash128.HashToUInt128(_version.Schema.Bytes.Span);

    private UInt128? _predicateKey;

    /// <summary>
    /// Says that the variant columns of <paramref name="keys"/>, by name, are read only through those
    /// top-level keys, which each object's path map lets its scan read alone.
    /// </summary>
    internal DatasetScanBuilder WithVariantKeys(IReadOnlyDictionary<string, string[]>? keys)
    {
        _variantKeys = keys;
        return this;
    }

    private IReadOnlyDictionary<string, string[]>? _variantKeys;

    /// <summary>
    /// Says that the top-level columns of <paramref name="keys"/>, by name, are read only through those functions of them,
    /// which the scan of each object read in the dataset's columns takes from its zones where they give a split's values.
    /// </summary>
    internal DatasetScanBuilder WithZoneKeys(Scanning.ZoneKeyReads.Request? keys)
    {
        _zoneKeys = keys;
        return this;
    }

    private Scanning.ZoneKeyReads.Request? _zoneKeys;

    /// <summary>
    /// The splits each object's scan of one lane reads ahead of the one it decodes, over a store whose read is a round
    /// trip (<see cref="ScanSpec.ReadAhead"/>): what an aggregation's lane is granted, which an object's scan reads as a
    /// file's would. Null grants nothing, and leaves a scan of rows to reserve its own (<see cref="ReadsAhead"/>).
    /// </summary>
    internal DatasetScanBuilder WithReadAhead(int? splits)
    {
        _readAhead = splits ?? 0;
        _readAheadGranted = splits is not null;
        return this;
    }

    private int _readAhead;

    /// <summary>Whether an aggregation granted the scan its reads ahead, none among them, which its objects read as granted.</summary>
    private bool _readAheadGranted;

    /// <summary>
    /// Runs every object's scan under <paramref name="options"/>: the batch cap, zone-map pruning,
    /// the degree of parallelism, the prefetch and compaction; <paramref name="keepEncodings"/> lets
    /// the decoders deliver dictionary and run-end columns encoded, <paramref name="sinkDecodes"/>
    /// says the consumer reads those forms itself, so that only the blocks it decodes count as decoded,
    /// and <paramref name="positionsUnread"/> that it reads no row's place, so that the rows an object
    /// deleted may leave its batches, when they are not compacted, by their selection alone.
    /// </summary>
    public DatasetScanBuilder WithOptions(ScanOptions options, bool keepEncodings, bool sinkDecodes = false, bool positionsUnread = false)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _keepEncodings = keepEncodings;
        _sinkDecodes = sinkDecodes;
        _positionsUnread = positionsUnread;
        return this;
    }

    /// <summary>The batches of every object the scan did not skip, in key order, borrowed: each is valid until the next is asked for.</summary>
    /// <remarks>
    /// With a prefetch, once the consumer reads past the scan's first batch, the next object is
    /// opened, and its first batch read and decoded, while the consumer reads the one before it: an
    /// object's open, its first request and its first decode then wait on nothing the consumer does.
    /// Two objects are open at once at most, and a consumer that stops at the first batch opens one.
    /// </remarks>
    public async IAsyncEnumerable<RecordBatch> ExecuteAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_orderPaths is { } paths)
        {
            await foreach (RecordBatch run in MergedAsync(paths, cancellationToken).ConfigureAwait(false))
            {
                yield return run;
            }

            yield break;
        }

        if (Answer() is { } answer && await _version.KeepsCountsAsync(cancellationToken).ConfigureAwait(false))
        {
            await foreach (RecordBatch batch in StatesAsync(answer, cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }

            yield break;
        }

        if (Lookup is { } lookup)
        {
            await foreach (RecordBatch batch in LookedUpAsync(lookup, cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }

            yield break;
        }

        if (_take is { Length: <= TakeAheadPlaces } && _options.Compact)
        {
            await foreach (RecordBatch batch in TakenAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }

            yield break;
        }

        // A scan opens the objects ahead of its turn, at any degree: its lanes decode an object's splits, and an object's open
        // is a wait on the store, which they took one after the other at a degree above one. A part of a question, which its
        // lanes take a piece at a time, finds its object opened by the question's opener instead (DatasetScanSource.OpenAhead).
        IAsyncEnumerable<PositionedObject> objects = WalkAsync(cancellationToken, granules: true);
        IAsyncEnumerator<PositionedObject> walk = (_rowsSet ? objects : OpenedAheadAsync(objects, counts: false, null, cancellationToken))
            .GetAsyncEnumerator(cancellationToken);
        await using (walk.ConfigureAwait(false))
        {
            using CancellationTokenSource stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bool prefetch = _options.Prefetch > 0;
            bool readOn = false;
            ObjectBatches? current = null;
            Task<ObjectBatches?>? ahead = null;
            try
            {
                current = await NextObjectAsync(walk, 1, stopped.Token).ConfigureAwait(false);
                while (current is { } reading)
                {
                    if (readOn && prefetch)
                    {
                        ahead ??= NextObjectAsync(walk, 2, stopped.Token);
                    }

                    for (bool more = reading.Any; more; more = await reading.Batches.MoveNextAsync().ConfigureAwait(false))
                    {
                        yield return reading.Batches.Current;
                        if (!readOn)
                        {
                            // Past the scan's first batch, the consumer reads on: the next object opens ahead.
                            readOn = true;
                            if (prefetch)
                            {
                                ahead ??= NextObjectAsync(walk, 2, stopped.Token);
                            }
                        }
                    }

                    current = null;
                    await reading.Batches.DisposeAsync().ConfigureAwait(false);
                    if (ahead is { } next)
                    {
                        ahead = null;
                        current = await next.ConfigureAwait(false);
                    }
                    else
                    {
                        current = await NextObjectAsync(walk, 1, stopped.Token).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                if (current is { } left)
                {
                    await left.Batches.DisposeAsync().ConfigureAwait(false);
                }

                if (ahead is { } late)
                {
                    // The consumer stopped, or a failure is on its way out: the object opened ahead
                    // holds rows nobody asked for, and whatever its open met is not this scan's answer.
                    await stopped.CancelAsync().ConfigureAwait(false);
                    await ((Task)late).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (late.IsCompletedSuccessfully && await late.ConfigureAwait(false) is { } unread)
                    {
                        await unread.Batches.DisposeAsync().ConfigureAwait(false);
                    }

                    VortexTelemetry.Ended(late, "dataset.read_ahead");
                }
            }
        }
    }

    /// <summary>An object being read: its batches as the dataset's rows, positioned on the first one when <paramref name="Any"/>.</summary>
    private readonly record struct ObjectBatches(IAsyncEnumerator<RecordBatch> Batches, bool Any);

    /// <summary>
    /// The next object the scan covers, opened and positioned on its first batch, or none past the
    /// last; <paramref name="open"/> is how many objects are open with it.
    /// </summary>
    private async Task<ObjectBatches?> NextObjectAsync(IAsyncEnumerator<PositionedObject> walk, int open, CancellationToken cancellationToken)
    {
        while (await walk.MoveNextAsync().ConfigureAwait(false))
        {
            PositionedObject held = walk.Current;
            if (Covered(held) == 0)
            {
                continue;
            }

            IAsyncEnumerator<RecordBatch> batches = ObjectAsync(held, open, cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                return new ObjectBatches(batches, await batches.MoveNextAsync().ConfigureAwait(false));
            }
            catch
            {
                await batches.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        return null;
    }

    /// <summary>
    /// The objects of <paramref name="walk"/>, in its order, each the consumer opens (<see cref="OpensAhead"/>, a count's
    /// over <paramref name="range"/> when <paramref name="counts"/>, or those <paramref name="opens"/> says) opened ahead of its turn by the scan's opener, the
    /// others passed on as they are: one ahead for the second object, then twice as many each time the consumer comes back,
    /// so that a question that stops at its first objects opens few more; as many as the session reads at once from the
    /// first for a consumer that reads every object (<paramref name="whole"/>), a count. What they hold stays within what
    /// the opener reserved (<see cref="ObjectOpener"/>). The consumer takes over the lease of the object it opens (<see cref="RentAsync"/>);
    /// one it leaves is given back once it asks for the next, and an open that failed is the consumer's failure only once
    /// it reaches that object. A question over 1 712 small objects of level 0 waited for each, 37 seconds at 20 ms a
    /// request; side by side, it waits for few. An object rented through the memo of level 0 (<see cref="ThroughMemo"/>) is
    /// passed on as it is too; over a version of those alone, or a store whose profile prices a request at no latency, the
    /// walk as it is.
    /// </summary>
    private async IAsyncEnumerable<PositionedObject> OpenedAheadAsync(
        IAsyncEnumerable<PositionedObject> walk, bool counts, KeyRange? range, [EnumeratorCancellation] CancellationToken cancellationToken,
        bool whole = false, Func<PositionedObject, bool>? opens = null)
    {
        IAsyncEnumerator<PositionedObject> objects = walk.GetAsyncEnumerator(cancellationToken);
        await using (objects.ConfigureAwait(false))
        {
            // The first object is handed over as the walk gives it: a scan of one object, as most of a question's parts are,
            // makes nothing more, and the rest is made when the consumer comes back for a second; for a consumer that reads
            // every object, once the walk has a second, the first then opened beside it.
            if (!await objects.MoveNextAsync().ConfigureAwait(false))
            {
                yield break;
            }

            PositionedObject first = objects.Current;
            bool more = true;
            if (!whole || !(more = await objects.MoveNextAsync().ConfigureAwait(false)))
            {
                yield return first;
                if (!more)
                {
                    yield break;
                }
            }

            // The objects opened ahead reserve in the question's memory, in one of their own for a scan of no question.
            ObjectOpener? opener = MayOpenAhead ? ObjectOpener.Start(_dataset, _version, _memory, _counters, cancellationToken) : null;
            _opener = opener;
            Queue<PositionedObject> waiting = new Queue<PositionedObject>();
            int window = whole && opener is not null ? opener.Most : 1;
            void Wait(in PositionedObject next)
            {
                if (opener is not null && OpensAhead(next, counts, range, opens))
                {
                    // A count reads the tail alone; a scan of rows opens whole an object that goes little past it.
                    opener.Open(next.Entry, rows: !counts);
                }

                waiting.Enqueue(next);
            }

            try
            {
                if (whole)
                {
                    Wait(first);
                    Wait(objects.Current);
                }

                while (true)
                {
                    while (more && (waiting.Count == 0 || (opener is not null && waiting.Count <= window && opener.HasRoom)))
                    {
                        if (!(more = await objects.MoveNextAsync().ConfigureAwait(false)))
                        {
                            break;
                        }

                        Wait(objects.Current);
                    }

                    if (waiting.Count == 0)
                    {
                        yield break;
                    }

                    PositionedObject held = waiting.Dequeue();
                    yield return held;
                    if (opener is not null)
                    {
                        window = Math.Min(opener.Most, window * 2);
                        await opener.GiveBackAsync(held.Entry).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                // A walk stopped early gives back what it opened ahead and the consumer did not take.
                if (opener is not null)
                {
                    _opener = null;
                    await opener.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Whether the consumer of a walk opens <paramref name="held"/>, and not through the memo of level 0: a scan of rows every
    /// object it covers rows of, a count those its entries do not settle over <paramref name="range"/> (<see cref="Settled"/>),
    /// any other question those <paramref name="opens"/> says it does.
    /// </summary>
    private bool OpensAhead(in PositionedObject held, bool counts, KeyRange? range, Func<PositionedObject, bool>? opens) =>
        !ThroughMemo(held, _variantKeys) && Covered(held) > 0 && (opens?.Invoke(held) ?? (!counts || !Settled(held, range)));

    /// <summary>
    /// The opener of this scan's objects ahead of their turn, while its walk runs (<see cref="OpenedAheadAsync"/>) or its states
    /// read rows (<see cref="StatesAsync"/>), and shared with the parts it reads them through (<see cref="Part"/>); null
    /// otherwise. The scan that made it gives it back.
    /// </summary>
    private ObjectOpener? _opener;

    /// <summary>One object's batches as the dataset's rows, its lease held until the last is read.</summary>
    private IAsyncEnumerable<RecordBatch> ObjectAsync(PositionedObject held, int open, CancellationToken cancellationToken) =>
        RowsAsync(held, open, cancellationToken);

    /// <summary>
    /// The scan of rows <c>[from, to)</c> <paramref name="filter"/> keeps, as this scan reads rows, with no states asked and
    /// none of its objects counted again: an answered object's edges, or the objects between those its counts answer.
    /// <paramref name="objects"/> are the objects the scan's walk found to hold those rows, which the part does not walk again.
    /// </summary>
    private DatasetScanBuilder Part(VortexExpr? filter, long from, long to, ReadOnlyMemory<PositionedObject> objects)
    {
        DatasetScanBuilder part = new DatasetScanBuilder(_dataset, _version)
        {
            _filter = filter,
            _mask = _mask,
            _indexes = _indexes,
            _summaries = _summaries,
            _lookupColumns = _lookupColumns,
            _from = from,
            _to = to,
            _rowsSet = true,
            _over = objects,
            _considers = false,
            _metrics = _metrics,
            _counters = _counters,
            _options = _options,
            _keepEncodings = _keepEncodings,
            _sinkDecodes = _sinkDecodes,
            _positionsUnread = _positionsUnread,
            _variantKeys = _variantKeys,
            _zoneKeys = _zoneKeys,
            _readAhead = _readAhead,
            _readAheadGranted = _readAheadGranted,
            _settles = _settles,
            _question = _question,
            _reads = _question is null ? LazyInitializer.EnsureInitialized(ref _reads) : null,

            // The objects this scan opened ahead for the rows its parts read: a part takes over their leases.
            _opener = _opener,
        };

        // A part of the scan's own filter takes what the scan worked out of it, of the filter, the projection and the
        // schema alone, rather than work it out again: the filter's paths and columns, its pruner, the key of its pages
        // (the filter's text formatted, the schema hashed whole). LookupColumns checks the filter itself.
        if (ReferenceEquals(filter, _filter))
        {
            part._pruner = _pruner;
            part._filterPaths = _filterPaths;
            part._filterColumns = _filterColumns;
            part._fieldsRead = _fieldsRead;
            part._fieldsJudged = _fieldsJudged;
            part._predicateKey = _predicateKey;
            part._sheetColumns = _sheetColumns;
            part._sheetColumnsKnown = _sheetColumnsKnown;
        }

        return part;
    }

    /// <summary>
    /// The objects this scan will read, in key order, each with its first row: the walk with its
    /// skips applied, and not one byte of any data object read.
    /// </summary>
    public IAsyncEnumerable<PositionedObject> ObjectsAsync(CancellationToken cancellationToken = default) =>
        WalkAsync(cancellationToken);

    /// <summary>The range on the sort key the entries can count the filter by, or null.</summary>
    private KeyRange? CountRange() => _filter is not null && _summaries ? KeyRange.Of(_dataset, _filter) : null;

    /// <summary>
    /// Whether every row the scan covers in an object is kept, known without opening it: there is
    /// no filter, or the object lies wholly inside the scan and inside a range on the sort key.
    /// </summary>
    private bool Settled(in PositionedObject held, KeyRange? range) =>
        _filter is null || (range is { } key && Whole(held) && key.Holds(held.Entry.Summaries));

    /// <summary>Whether the scan covers every row of an object.</summary>
    private bool Whole(in PositionedObject held) =>
        _take is null && _from <= held.FirstRow && held.FirstRow + held.Entry.Rows <= _to;

    /// <summary>The object's rows the scan covers: those it takes by index, or its part of the range.</summary>
    private long Covered(in PositionedObject held)
    {
        if (_take is not null)
        {
            return TakenBy(held).Count;
        }

        long lower = Math.Max(_from, held.FirstRow);
        long upper = Math.Min(_to, held.FirstRow + held.Entry.Rows);
        if (held.Granules is { } part)
        {
            lower = Math.Max(lower, held.FirstRow + part.Start);
            upper = Math.Min(upper, held.FirstRow + part.End);
        }

        return Math.Max(upper - lower, 0);
    }

    /// <summary>Where the object's rows begin and how many there are among the rows the scan takes.</summary>
    private (int First, int Count) TakenBy(in PositionedObject held)
    {
        ReadOnlySpan<long> take = _take!.Value.Span;
        int first = LowerBound(take, held.FirstRow);
        int end = LowerBound(take, held.FirstRow + held.Entry.Rows);
        return (first, end - first);
    }

    private static int LowerBound(ReadOnlySpan<long> sorted, long value)
    {
        int found = sorted.BinarySearch(value);
        return found >= 0 ? found : ~found;
    }

    private static int Narrow(long value) => (int)Math.Min(value, int.MaxValue);

    /// <summary>
    /// The pruner of the scan's filter over summaries, made once a builder: six walks of a question asked for it, and each
    /// made its own, the filter's columns collected and a zone pruner set up each time. It is safe beside itself: a lane
    /// that finds its scratch taken makes one of its own.
    /// </summary>
    private SummaryPruner? Pruner() => _summaries && _filter is { } filter ? _pruner ??= new SummaryPruner(filter) : null;

    // The filter's pruner, made at the first walk; Where lets it go with the filter it was made of.
    private SummaryPruner? _pruner;

    /// <summary>
    /// The objects the scan walks: those the summaries keep; with <paramref name="granules"/>, those whose key range the
    /// filter does not refute, judged first since the tree holds their keys, then of them those the sheets do not refute,
    /// by the ranges of their granules the key's pruning keeps.
    /// </summary>
    private IAsyncEnumerable<PositionedObject> WalkAsync(CancellationToken cancellationToken, bool granules = false)
    {
        KeyPruning? pruning = granules && _summaries && _indexes && _take is null ? KeyPruningOf(_filter) : null;
        IAsyncEnumerable<PositionedObject> walk = SheetsAsync(HeldAsync(pruning, cancellationToken), cancellationToken);
        return pruning is not null ? KeyPrunedAsync(walk, pruning, cancellationToken) : walk;
    }

    /// <summary>
    /// The objects that may hold a row of the filter, whole and in the tree's order, none opened: those the summaries keep, then
    /// those whose key range the filter does not refute, then those the index of their partition or their columns' sheets and
    /// indexes do not, which note the granules to read of each (<see cref="GranulesOf"/>). What a change of rows opens.
    /// </summary>
    internal IAsyncEnumerable<PositionedObject> MayHoldAsync(CancellationToken cancellationToken)
    {
        IAsyncEnumerable<PositionedObject> walk = HeldAsync(KeyPruningOf(_filter), cancellationToken);
        if (_filter is { } filter && LookupOf(filter, _version.Header.Identifiers) is { } lookup && PartitionLookup.Of(_dataset, _version, lookup) is { } partitions)
        {
            walk = IndexedAsync(walk, partitions, cancellationToken);
        }

        return SheetsAsync(walk, cancellationToken);
    }

    /// <summary>
    /// The objects of <paramref name="walk"/> the index of their partition does not say hold none of the values
    /// <paramref name="partitions"/> seeks, those it does not cover among them: the indexes read side by side, a page each past
    /// their directory. The places a value lies at are kept for the read of the object, whose rows a deletion leaves in place.
    /// </summary>
    private async IAsyncEnumerable<PositionedObject> IndexedAsync(
        IAsyncEnumerable<PositionedObject> walk, PartitionLookup partitions, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using CancellationTokenSource stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            List<(PositionedObject Held, bool Indexed)> objects = [];
            await foreach (PositionedObject held in walk.ConfigureAwait(false))
            {
                bool indexed = OwnColumns(held);
                objects.Add((held, indexed));
                if (indexed)
                {
                    partitions.Ahead(held, stopped.Token);
                }
            }

            foreach ((PositionedObject held, bool indexed) in objects)
            {
                if (indexed && await partitions.BlocksAsync(held, cancellationToken).ConfigureAwait(false) is { } located)
                {
                    if (located.Blocks.Length == 0)
                    {
                        continue;
                    }

                    (_places ??= [])[held.Entry.Uid] = located;
                }

                yield return held;
            }
        }
        finally
        {
            await stopped.CancelAsync().ConfigureAwait(false);
            await partitions.SettleAsync().ConfigureAwait(false);
        }
    }

    // By the uid of an object the index of its partition covers, the places that may hold a value of the filter's identifier
    // and the rows of a place (IndexedAsync); null before any.
    private Dictionary<UInt128, (uint[] Blocks, int BlockRows)>? _places;

    /// <summary>
    /// The blocks of <paramref name="file"/>, the object <paramref name="entry"/> names, where a row of the filter may lie by the
    /// indexes <see cref="MayHoldAsync"/> read; null for every block.
    /// </summary>
    internal Compute.BlockMask? GranulesOf(VortexFile file, ObjectEntry entry)
    {
        Compute.BlockMask? kept = Volatile.Read(ref _narrowed) is { } narrowed && narrowed.TryGetValue(entry.Uid, out ulong[]? granules) ? Masked(file, granules) : null;
        if (_places is null || !_places.TryGetValue(entry.Uid, out (uint[] Blocks, int BlockRows) located))
        {
            return kept;
        }

        long rows = file.LayoutTree.Root.RowCount;
        kept ??= new Compute.BlockMask(rows, Scanning.SplitPlan.NaturalBatchRows(file.LayoutTree));
        ulong[] held = new ulong[(kept.BlockCount + 63) / 64];
        foreach (uint place in located.Blocks)
        {
            long from = (long)place * located.BlockRows;
            long to = Math.Min(from + located.BlockRows, rows);
            for (long block = from / kept.BlockRows; block * kept.BlockRows < to; block++)
            {
                held[block >> 6] |= 1UL << (int)(block & 63);
            }
        }

        kept.Keep(held);
        return kept;
    }

    /// <summary>
    /// The objects that hold the scan's rows and its summaries keep, in the order of their rows, counted in
    /// <paramref name="metrics"/>: those a walk of the question or of the scan this one is a part of kept already
    /// (<see cref="Over"/>), or the walk of the version's trees, less the entries <paramref name="covered"/> passes over, and
    /// those that hold none of the rows the scan takes by index.
    /// </summary>
    private IAsyncEnumerable<PositionedObject> PlacedObjectsAsync(
        DatasetScanCounters? metrics, CancellationToken cancellationToken, Func<int, InternalEntry, bool>? covered = null) =>
        _over is { } known && covered is null
            ? new KnownObjects(known, metrics)
            : _version.WalkAsync(Pruner(), _from, _to, metrics, cancellationToken, covered, _take);

    /// <summary>The objects a scan reads that another walk kept, handed over in their order with no read and no page of a tree.</summary>
    private sealed class KnownObjects(ReadOnlyMemory<PositionedObject> objects, DatasetScanCounters? metrics) : IAsyncEnumerable<PositionedObject>
    {
        public IAsyncEnumerator<PositionedObject> GetAsyncEnumerator(CancellationToken cancellationToken = default) => new Enumerator(objects, metrics, cancellationToken);

        private sealed class Enumerator(ReadOnlyMemory<PositionedObject> objects, DatasetScanCounters? metrics, CancellationToken cancellationToken) : IAsyncEnumerator<PositionedObject>
        {
            private int _at = -1;

            public PositionedObject Current => objects.Span[_at];

            public ValueTask<bool> MoveNextAsync()
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_at + 1 >= objects.Length)
                {
                    return new ValueTask<bool>(false);
                }

                _at++;
                if (metrics is { } counters)
                {
                    lock (counters)
                    {
                        counters.ObjectsConsidered++;
                    }
                }

                return new ValueTask<bool>(true);
            }

            public ValueTask DisposeAsync() => default;
        }
    }

    /// <summary>The objects the summaries keep and <paramref name="pruning"/>, when there is one, does not refute the key range of: no read past the tree's.</summary>
    private IAsyncEnumerable<PositionedObject> HeldAsync(KeyPruning? pruning, CancellationToken cancellationToken)
    {
        IAsyncEnumerable<PositionedObject> walk = PlacedObjectsAsync(_considers ? _metrics : null, cancellationToken);
        return pruning is null ? walk : KeyHeldAsync(walk, pruning, cancellationToken);
    }

    /// <summary>The objects of <paramref name="walk"/> their sheets do not refute the filter by (<see cref="SheetPrunedAsync"/>), when it asks a column for values.</summary>
    private IAsyncEnumerable<PositionedObject> SheetsAsync(IAsyncEnumerable<PositionedObject> walk, CancellationToken cancellationToken) =>
        _summaries && _filter is { } filter && (SheetPruning.Asks(filter, _version.Schema.DType) || SheetPaths() is { Count: > 0 })
            ? SheetPrunedAsync(walk, filter, cancellationToken)
            : walk;

    /// <summary>The objects of <paramref name="walk"/> whose key range the filter does not refute (<see cref="KeyPruning.MayHold"/>), with no read.</summary>
    private async IAsyncEnumerable<PositionedObject> KeyHeldAsync(
        IAsyncEnumerable<PositionedObject> walk, KeyPruning pruning, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (PositionedObject held in walk.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (KeyRefutes(pruning, held, out _))
            {
                if (_considers && _metrics is { } skipped)
                {
                    lock (skipped)
                    {
                        skipped.ObjectsPrunedByKey++;
                    }
                }

                continue;
            }

            yield return held;
        }
    }

    /// <summary>
    /// Whether <paramref name="pruning"/> refutes the keys of the object <paramref name="held"/>, from its tree key's to its last
    /// key, with no read; <paramref name="first"/> its first key, empty for an object of no key.
    /// </summary>
    private static bool KeyRefutes(KeyPruning pruning, in PositionedObject held, out ReadOnlyMemory<byte> first)
    {
        first = held.TreeKey.Length > VortexDataset.UidBytes ? VortexDataset.OrderOf(held.TreeKey) : default;
        return !first.IsEmpty && !pruning.MayHold(first.Span, held.Entry.LastKey.Span);
    }

    /// <summary>
    /// The objects of <paramref name="walk"/> as the key's pruning keeps them (<see cref="KeyPruning"/>): an object whose key
    /// range the filter refutes is passed over unopened, and one that keeps a sparse index is read by the ranges of its
    /// granules the filter may keep a row of, a part of it each. An object with marked rows, whose index counts its rows
    /// before the marks, is read whole past its range.
    /// </summary>
    private async IAsyncEnumerable<PositionedObject> KeyPrunedAsync(
        IAsyncEnumerable<PositionedObject> walk, KeyPruning pruning, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The indexes of the next objects are asked while the walk goes on, their reads in one wave rather than a round trip
        // each; an index in hand, with nothing asked before it still waiting, answers at once and makes no task. Those still
        // on their way when the walk fails or its caller stops are called off and awaited (Ahead), none reading past it.
        Ahead<PositionedObject, (List<(int First, int End)> Ranges, Indexes.GranuleGrid Grid)?> ahead =
            new(SmallReads.First, SmallReads.Of(_dataset), "dataset.read_ahead", cancellationToken);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable aheadEnds = ahead.ConfigureAwait(false);
        await foreach (PositionedObject held in walk.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (KeyRefutes(pruning, held, out ReadOnlyMemory<byte> first))
            {
                if (_considers && _metrics is { } skipped)
                {
                    lock (skipped)
                    {
                        skipped.ObjectsPrunedByKey++;
                    }
                }

                continue;
            }

            // The object whose index is in hand: this one, when nothing asked before it waits, or the oldest asked once the
            // window is full, this one then kept behind the others.
            (PositionedObject Held, (List<(int First, int End)> Ranges, Indexes.GranuleGrid Grid)? Kept)? ready = null;
            ValueTask<(List<(int First, int End)> Ranges, Indexes.GranuleGrid Grid)?> asked = KeptGranulesAsync(held, pruning, first, read: true, ahead.Token);
            if (asked.IsCompletedSuccessfully && ahead.Count == 0)
            {
                ready = (held, await asked.ConfigureAwait(false));
            }
            else
            {
                if (!ahead.HasRoom)
                {
                    ready = await ahead.NextAsync().ConfigureAwait(false);
                }

                ahead.Begin(held, asked);
            }

            if (ready is not ({ } readyHeld, var readyKept))
            {
                continue;
            }

            if (Whole(readyKept) || Narrows(readyHeld, readyKept))
            {
                yield return readyHeld;
                continue;
            }

            foreach ((int from, int end) in readyKept!.Value.Ranges)
            {
                yield return ByGranules(readyHeld, readyKept.Value.Grid, from, end);
            }
        }

        while (ahead.Count > 0)
        {
            (PositionedObject last, (List<(int First, int End)> Ranges, Indexes.GranuleGrid Grid)? read) = await ahead.NextAsync().ConfigureAwait(false);
            if (Whole(read) || Narrows(last, read))
            {
                yield return last;
                continue;
            }

            foreach ((int from, int end) in read!.Value.Ranges)
            {
                yield return ByGranules(last, read.Value.Grid, from, end);
            }
        }
    }

    /// <summary>
    /// Whether an object is read whole, <paramref name="kept"/> the ranges of granules its index keeps: none read, or all kept;
    /// the granules and objects pruned counted.
    /// </summary>
    private bool Whole((List<(int First, int End)> Ranges, Indexes.GranuleGrid Grid)? kept)
    {
        if (kept is not ({ } ranges, var keys))
        {
            return true;
        }

        int granules = 0;
        foreach ((int from, int end) in ranges)
        {
            granules += end - from;
        }

        if (_considers && _metrics is { } metrics)
        {
            lock (metrics)
            {
                metrics.GranulesPrunedByKey += keys.Granules - granules;
                metrics.ObjectsPrunedByKey += ranges.Count == 0 ? 1 : 0;
            }
        }

        return ranges.Count == 1 && ranges[0] == (0, keys.Granules);
    }

    /// <summary>
    /// Whether <paramref name="held"/> is read once by the granules its index keeps, <paramref name="kept"/>, noted where
    /// its read takes them alone (<see cref="Narrow(PositionedObject, ulong[])"/>): an object of the version's columns, with
    /// no row marked, under the scan's filter, whose index keeps several ranges of them. A part a range waited a round trip
    /// each, read one after the other: the last quarter of an hour of 600 services under a key they lead was 600 ranges an
    /// object.
    /// </summary>
    private bool Narrows(in PositionedObject held, (List<(int First, int End)> Ranges, Indexes.GranuleGrid Grid)? kept)
    {
        if (kept is not ({ Count: > 1 } ranges, var keys) || held.Entry.HasDeletions || _take is not null || _filter is null
            || !_version.Schema.Holds(held.Entry))
        {
            return false;
        }

        ulong[] granules = new ulong[(keys.Granules + 63) / 64];
        foreach ((int from, int end) in ranges)
        {
            for (int granule = from; granule < end; granule++)
            {
                granules[granule >> 6] |= 1UL << (granule & 63);
            }
        }

        Narrow(held, granules);
        return true;
    }

    /// <summary><paramref name="held"/> read by its granules from <paramref name="from"/> to <paramref name="end"/>.</summary>
    private static PositionedObject ByGranules(PositionedObject held, Indexes.GranuleGrid keys, int from, int end) => held with
    {
        Granules = new RowRange((long)from * keys.GranuleRows, Math.Min((long)end * keys.GranuleRows, keys.Rows)),
    };

    /// <summary>
    /// The ranges of the granules of the object <paramref name="held"/>, <paramref name="first"/> its first key, that its key's
    /// sparse index keeps under <paramref name="pruning"/>, with the object's granules; null when the object has rows marked,
    /// keeps no index, the index can refute none of its granules (<see cref="KeyPruning.IndexMayRefute"/>), its key range
    /// keeps every granule (<see cref="KeyPruning.HoldsWhole"/>), reading the index weighs more than it may spare
    /// (<see cref="ReadsKeyIndex"/>), or a page of it does not hold the keys its table names; and, unless
    /// <paramref name="read"/>, when the pruning has not searched it yet.
    /// </summary>
    /// <remarks>
    /// The index is read for the search and given back: the pruning keeps the ranges for the question, whose other parts ask
    /// them (<see cref="KeyPruning.TryKept"/>) before they would read the index again, and its bytes stay in the session's
    /// caches. One kept in hand made each question on a pod's exceptions after one on a service search every object's index
    /// for no granule refuted, 4.6 ms and 2 MB a question where it takes 0.17 ms and 63 KB (2026-11-02): none is now.
    /// </remarks>
    internal async ValueTask<(List<(int First, int End)> Ranges, Indexes.GranuleGrid Grid)?> KeptGranulesAsync(
        PositionedObject held, KeyPruning pruning, ReadOnlyMemory<byte> first, bool read, CancellationToken cancellationToken)
    {
        // Whether rows are marked is the entry's count: the vector itself may lie in a commit object nothing has read yet.
        if (held.Entry.HasDeletions || held.Entry.Contents is not { KeyIndex: { } index } contents)
        {
            return null;
        }

        DatasetSchema schema = _version.Schema;
        int prefix = schema.Partitioned && !first.IsEmpty ? schema.Tree!.PrefixLength(first.Span, 1) : 0;
        ReadOnlyMemory<byte> partition = prefix > 0 ? first[..prefix] : default;
        if (pruning.TryKept(held.Entry.Uid, partition.Span, out List<(int First, int End)> known, out Indexes.GranuleGrid grid))
        {
            return (known, grid);
        }

        if (!read || !ReadsKeyIndex(held)
            || !pruning.IndexMayRefute(held.Summaries(schema), held.Entry.PhysicalRows) || pruning.HoldsWhole(first.Span, held.Entry.LastKey.Span)
            || await KeysAsync(held, contents, index, cancellationToken).ConfigureAwait(false) is not { } keys)
        {
            return null;
        }

        using (keys)
        {
            if (keys.Rows != held.Entry.PhysicalRows)
            {
                return null;
            }

            try
            {
                return (pruning.Granules(held.Entry.Uid, keys, partition.Span), keys.Grid);
            }
            catch (VortexFormatException)
            {
                // A page that does not hold the keys its table names: the object is read as if it kept no index, and the
                // damage counted, which a read that only slowed would leave nobody to learn.
                DatasetTelemetry.KeyIndexUnreadable();
                return null;
            }
        }
    }

    /// <summary>
    /// The sparse index of the object <paramref name="held"/>, for one search, which disposes it: read through its open when
    /// it lies in the tail the open reads, the object then kept open by the handle's cache for the read of its granules; with
    /// no open otherwise.
    /// </summary>
    private async ValueTask<Indexes.GranuleKeys?> KeysAsync(
        PositionedObject held, Indexes.ObjectContents contents, Indexes.IndexSegment index, CancellationToken cancellationToken)
    {
        if (!PathCosts.InOpen(held.Entry, index))
        {
            return await _dataset.KeyIndexAsync(held.Entry, contents, cancellationToken).ConfigureAwait(false);
        }

        // Through the object's open, whose tail holds the index; a copy written again in memory holds none of the object's regions.
        ObjectLease lease = await RentAsync(held, cancellationToken).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            return await _dataset.KeyIndexAsync(held.Entry, contents, cancellationToken, lease.IsCopy ? null : lease.File).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The objects of <paramref name="walk"/> their column sheets do not refute <paramref name="filter"/> by: an object
    /// whose sheets are to be read (<see cref="ReadsSheets"/>) has them read with no open of it, those of the walk's next
    /// objects side by side (<see cref="SheetWindow"/>), and one that lacks every value an equality or a set asks for there is
    /// passed over. An object with none passes at once while no other waits, so that a walk of small objects holds and
    /// allocates nothing.
    /// </summary>
    private async IAsyncEnumerable<PositionedObject> SheetPrunedAsync(
        IAsyncEnumerable<PositionedObject> walk, VortexExpr filter, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        SheetWindow? window = null;
        try
        {
            await foreach (PositionedObject held in walk.ConfigureAwait(false))
            {
                bool reads = ReadsSheets(held);
                if (!reads && window is not { Count: > 0 })
                {
                    yield return held;
                    continue;
                }

                window ??= SheetsAhead(filter, SheetPruning.Columns(filter, _version.Schema.DType), whole: false, cancellationToken);
                while (!window.HasRoom)
                {
                    (PositionedObject oldest, bool may) = await window.NextAsync().ConfigureAwait(false);
                    if (may)
                    {
                        yield return oldest;
                    }
                }

                window.Begin(held, reads);
            }

            while (window is { Count: > 0 })
            {
                (PositionedObject oldest, bool may) = await window.NextAsync().ConfigureAwait(false);
                if (may)
                {
                    yield return oldest;
                }
            }
        }
        finally
        {
            if (window is not null)
            {
                await window.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The window through which the scan reads the sheets of <paramref name="columns"/> of its next objects, through their partitions' indexes.</summary>
    private SheetWindow SheetsAhead(VortexExpr filter, List<int> columns, bool whole, CancellationToken cancellationToken) => new SheetWindow(
        _dataset, _version.Schema, filter, columns, _considers ? _metrics : null, _narrowing ??= Narrow, LocatesOf(filter, columns), SheetPaths(), whole, cancellationToken);

    /// <summary>
    /// Keeps the granules of the object <paramref name="held"/> a selected row may lie in, which its read takes alone: those
    /// both its key's index and its sheets keep, when each narrowed it.
    /// </summary>
    private void Narrow(PositionedObject held, ulong[] granules)
    {
        System.Collections.Concurrent.ConcurrentDictionary<UInt128, ulong[]> narrowed = Volatile.Read(ref _narrowed)
            ?? Interlocked.CompareExchange(ref _narrowed, new System.Collections.Concurrent.ConcurrentDictionary<UInt128, ulong[]>(), null)
            ?? _narrowed!;
        narrowed.AddOrUpdate(held.Entry.Uid, static (_, granules) => granules, static (_, before, granules) => before.Length == granules.Length ? Both(before, granules) : granules, granules);
    }
}

/// <summary>One data object and where its rows start in the dataset.</summary>
/// <param name="Entry">Its leaf entry, summaries included.</param>
/// <param name="FirstRow">Its first row among the dataset's, in the tree's order.</param>
internal readonly record struct PositionedObject(ObjectEntry Entry, long FirstRow)
{
    /// <summary>The level whose tree holds it; level 0 is the one an append lands in.</summary>
    public int Level { get; init; }

    /// <summary>
    /// The rows of the object, its own, that a read takes of it: the granules the key's pruning kept, one range a part
    /// (<see cref="KeyPruning"/>); null for every row.
    /// </summary>
    internal RowRange? Granules { get; init; }

    /// <summary>Its key in that tree: what orders it, then its uid.</summary>
    internal ReadOnlyMemory<byte> TreeKey { get; init; }

    /// <summary>
    /// Its entry's summaries, the first column of <paramref name="key"/> bounded by its keys where they do not bound it, a
    /// text's (<see cref="DatasetKey.Bounded"/>): its smallest key, which its tree key leads with, and its largest, which
    /// its entry states. The entry's own when the dataset has no key, or the object states no largest.
    /// </summary>
    internal ObjectSummaries Summaries(DatasetKey? key)
    {
        if (key is null || Entry.LastKey.IsEmpty || TreeKey.Length <= VortexDataset.UidBytes)
        {
            return Entry.Summaries;
        }

        if (Entry.ByKey is { } known && known.Holds(key, TreeKey))
        {
            return known.Summaries;
        }

        ObjectSummaries bounded = key.Bounded(Entry.Summaries, VortexDataset.OrderOf(TreeKey).Span, Entry.LastKey.Span, exact: !Entry.HasDeletions);
        Entry.ByKey = new KeyBounded(key, TreeKey, bounded);
        return bounded;
    }

    /// <summary>
    /// Its entry's summaries with what its keys prove under <paramref name="schema"/>'s layout, a partition leading them or
    /// not (<see cref="DatasetSchema.Bounded"/>): the partition's column, and the key's first column between its smallest key,
    /// which its tree key leads with, and its largest, which its entry states.
    /// </summary>
    internal ObjectSummaries Summaries(DatasetSchema schema)
    {
        if (TreeKey.Length <= VortexDataset.UidBytes)
        {
            return Entry.Summaries;
        }

        if (Entry.BySchema is { } known && known.Holds(schema, TreeKey))
        {
            return known.Summaries;
        }

        ObjectSummaries bounded = schema.Bounded(Entry.Summaries, VortexDataset.OrderOf(TreeKey).Span, Entry.LastKey.Span, exact: !Entry.HasDeletions);
        Entry.BySchema = new KeyBounded(schema, TreeKey, bounded);
        return bounded;
    }
}

/// <summary>An entry's summaries bounded by what its keys prove (<see cref="ObjectEntry.BySchema"/>): by what, under which tree key.</summary>
/// <param name="By">The schema or the key that bound them.</param>
/// <param name="TreeKey">The entry's key in the tree they were bound under.</param>
/// <param name="Summaries">The summaries bounded.</param>
internal sealed record KeyBounded(object By, ReadOnlyMemory<byte> TreeKey, ObjectSummaries Summaries)
{
    /// <summary>Whether they are what <paramref name="by"/> bounds under <paramref name="treeKey"/>.</summary>
    internal bool Holds(object by, ReadOnlyMemory<byte> treeKey) => ReferenceEquals(By, by) && TreeKey.Span.SequenceEqual(treeKey.Span);
}

/// <summary>What a dataset scan would read, and what it costs.</summary>
/// <param name="Version">The version it would read.</param>
/// <param name="ObjectsByLevel">How many objects each level holds, level 0 first.</param>
/// <param name="Lag">
/// The objects level 0 holds above its ceiling: the extra objects every key lookup has to touch
/// until compaction catches up, and zero when it has.
/// </param>
/// <param name="IsKeyed">
/// Whether a sort key is declared. Without one, levels are size tiers and a lookup touches
/// every object the summaries cannot refute, which is output-sensitive and not bounded.
/// </param>
/// <param name="Objects">The objects the scan would open.</param>
/// <param name="Rows">Their rows, before the filter.</param>
/// <param name="ObjectsSkipped">Objects whose own summaries refuted the predicate.</param>
/// <param name="SubtreesSkipped">Child pages a node's summaries refuted, unread.</param>
/// <param name="Order">The column a key-ordered scan delivers its rows by, or null for the tree's order.</param>
/// <param name="Cursors">
/// The most objects the scan will hold open at once: one in the tree's order, two with a prefetch,
/// which opens the next object ahead; key-ordered on the sort key, level 0's objects and one
/// per level above it; on any other column, every object it would open.
/// </param>
internal sealed record DatasetPlan(
    ulong Version,
    IReadOnlyList<long> ObjectsByLevel,
    long Lag,
    bool IsKeyed,
    long Objects,
    long Rows,
    long ObjectsSkipped,
    long SubtreesSkipped,
    string? Order,
    long Cursors);
