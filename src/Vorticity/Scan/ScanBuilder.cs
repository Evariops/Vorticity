using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Columns;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Types;

namespace Vorticity.Scanning;

/// <summary>Builds and launches one scan over an open <see cref="VortexFile"/>.</summary>
/// <remarks>
/// <para>
/// A builder is not thread-safe and is meant to be used and discarded. The
/// <see cref="IAsyncEnumerable{T}"/> it produces is independent of it: mutating the builder
/// afterwards does not change an enumeration already handed out.
/// </para>
/// <para>
/// The filter is applied before the projection, so it sees columns the projection does not.
/// Compiling a scan therefore produces two masks -- what the caller projected, and that unioned
/// with every field the filter references -- plans the scan under the wider one, and lets the
/// enumerator trim back down once the filter has run.
/// </para>
/// </remarks>
internal sealed class ScanBuilder
{
    private static int s_defaultDegree = 1;

    private readonly VortexFile _file;
    private FieldMaskBuilder? _fields;
    private VortexExpr? _filter;
    private List<FieldExpr>? _filterPaths;
    private bool _prune = true;
    private bool _indexes = true;
    private RowSelection? _take;
    private RowRange _rows;
    private bool _rowsSet;
    private int _maxBatchRows;
    private int _windowRows = FlatLayoutReader.WindowRows;
    private int _degree = Volatile.Read(ref s_defaultDegree);
    private ScanCounters? _metrics;
    private TerminalTiers _tiers = TerminalTiers.All;
    private string? _orderPath;
    private string[]? _orderComposite;
    private bool _descending;
    private int _prefetch;
    private bool _compact = true;
    private bool _reverse;

    /// <summary>
    /// Reads the splits last one first, each still in file order: what a caller that wants the
    /// rows in the reverse of file order reverses a batch at a time.
    /// </summary>
    internal ScanBuilder InReverse()
    {
        _reverse = true;
        return this;
    }

    /// <summary>
    /// Decodes up to <paramref name="batches"/> ahead of the consumer, so the decode overlaps the caller's work, within the
    /// degree: a caller's thread is one of the degree, and at a degree of 1 nothing is decoded ahead. A consumer that holds
    /// a lane of the session's itself (<see cref="WithConsumerLane"/>) decodes ahead on lanes of the session's free now.
    /// </summary>
    internal ScanBuilder WithPrefetch(int batches)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(batches);
        _prefetch = batches;
        return this;
    }

    /// <summary>
    /// Says that the scan's consumer holds a lane of the session's for its own flow, a compaction job's merge: the batches
    /// it asks ahead (<see cref="WithPrefetch"/>) are decoded on lanes of the session's free now, beside it, whatever the
    /// scan's degree, and on its own flow when none is.
    /// </summary>
    internal ScanBuilder WithConsumerLane()
    {
        _consumerLane = true;
        return this;
    }

    private bool _consumerLane;

    /// <summary>
    /// Has the scan hand its batches over to <paramref name="handover"/>'s consumer, which keeps each one it takes past the
    /// next step, until it gives it back: a compaction's input windows, read by its writers until they copied their runs.
    /// </summary>
    internal ScanBuilder WithHandover(BatchHandover handover)
    {
        _handover = handover;
        return this;
    }

    private BatchHandover? _handover;

    /// <summary>Whether a filtered batch is compacted; false delivers whole blocks with the passing rows marked.</summary>
    internal ScanBuilder WithCompaction(bool compact)
    {
        _compact = compact;
        return this;
    }

    private bool _keepEncodings;
    private bool _sinkDecodes;
    private ApartVariants _variantsApart;

    /// <summary>
    /// Decodes nothing ahead and reads the next <paramref name="splits"/> splits of a scan of one lane
    /// while it decodes one, over a source whose read is a round trip (<see cref="ScanSpec.ReadAhead"/>):
    /// a prefetch of minus that many, in the field a prefetch is held in, since these paths are held to a
    /// ceiling in bytes.
    /// </summary>
    internal ScanBuilder WithReadAhead(int splits)
    {
        _prefetch = -splits;
        return this;
    }

    /// <summary>
    /// Has this scan of rows read ahead, over a source whose read is a round trip, as many of its splits as a pass's lanes
    /// keep in flight together (<see cref="AggregationEngine.TotalAhead"/>), whatever its own lanes, which decode no more of
    /// them at once than they would: reserved in <paramref name="question"/>'s memory as a pass reserves them, or in one of
    /// its own for a scan asked of no question, half as many at a time while they would take more than a quarter of what the
    /// budget has left, the rest being for the operators the rows go to, and none below two, the scan then reading what it
    /// decodes. A scan whose splits all lie in the same chunks has none to read ahead, and the small objects of a dataset read
    /// side by side would each reserve several. The reservation, held while the scan reads; the default when it reads none ahead.
    /// </summary>
    internal QueryMemory.Reservation ReserveReadsAhead(QueryMemory? question)
    {
        if (_file.Source.CostsNoRoundTrip || LargestSplitBytes(ahead: true) is not (> 0 and var split))
        {
            return default;
        }

        QueryMemory.Reservation reserved = ReadAheadPool.Reserve(question, _file.Session, split, AggregationEngine.ReadAheadMost, out int ahead);
        if (ahead > 0)
        {
            WithReadAhead(ReadAheadPool.ForRows(ahead));
        }

        return reserved;
    }

    /// <summary>Lets the decoders deliver dictionary and run-end columns in their encoded form.</summary>
    /// <param name="keep">Whether they may.</param>
    /// <param name="sinkDecodes">Whether the consumer reads the encoded forms itself, so that only the blocks it decodes count as decoded.</param>
    internal ScanBuilder WithEncodings(bool keep, bool sinkDecodes = false)
    {
        _keepEncodings = keep;
        _sinkDecodes = sinkDecodes;
        return this;
    }

    private bool _pruned;
    private BlockMask? _live;

    /// <summary>Hands the scan the filter's mask of live blocks, refined already, so that it reads no structure to refine it again.</summary>
    /// <param name="live">The mask, or null when no structure prunes anything.</param>
    internal ScanBuilder WithPruned(BlockMask? live)
    {
        _pruned = true;
        _live = live;
        return this;
    }

    /// <summary>
    /// Says that the variant columns of <paramref name="keys"/>, by name, are read only through those
    /// top-level keys: where the file's path map holds them, each chunk reads the keys' ranges alone
    /// and decodes them as columns (<see cref="Indexes.VariantKeyReads"/>), never the variant whole.
    /// </summary>
    internal ScanBuilder WithVariantKeys(IReadOnlyDictionary<string, string[]>? keys)
    {
        _variantKeys = keys;
        return this;
    }

    private IReadOnlyDictionary<string, string[]>? _variantKeys;

    /// <summary>
    /// Says what the question this scan belongs to read already, which its pruning reads the variant directories through,
    /// and keeps what it reads for the question's other scans (<see cref="Indexes.QuestionReads"/>).
    /// </summary>
    internal ScanBuilder WithQuestionReads(Indexes.QuestionReads? question)
    {
        _question = question;
        return this;
    }

    private Indexes.QuestionReads? _question;

    /// <summary>
    /// Says that the top-level columns of <paramref name="keys"/>, by name, are read only through those functions of them:
    /// a split whose zones send each function to one value takes the zones' values in place of the column, which it then
    /// does not read (<see cref="ZoneKeyReads"/>), for a consumer that keeps the encodings and a scan in the file's order.
    /// </summary>
    internal ScanBuilder WithZoneKeys(ZoneKeyReads.Request? keys)
    {
        _zoneKeys = keys;
        return this;
    }

    private ZoneKeyReads.Request? _zoneKeys;

    /// <summary>
    /// Counts the scan's blocks, its reads' and its batches', for <paramref name="account"/>: the question the scan serves.
    /// Null, the scan counts under an account of its own, under its session's memory budget, closed when it ends.
    /// </summary>
    internal ScanBuilder WithAccount(Buffers.MemoryAccount? account)
    {
        _account = account;
        return this;
    }

    private Buffers.MemoryAccount? _account;

    /// <summary>
    /// Reads a part of a chunk by its granules alone (spec C, 2), where <paramref name="geometry"/> knows the chunk's tree
    /// and marks: what a dataset's object, whose table of contents names them, gives a read of a few of its granules. Null
    /// reads every chunk whole.
    /// </summary>
    internal ScanBuilder WithGranules(Indexes.GranuleGeometry? geometry)
    {
        _granules = geometry;
        return this;
    }

    private Indexes.GranuleGeometry? _granules;

    /// <summary>
    /// Reads only the blocks <paramref name="granted"/> keeps, those where a row the filter selects may lie by structures the
    /// caller read, a dataset's object's index of where its values lie (spec D, 4.3): the scan's pruning starts from them
    /// and adds its own. Null for every block.
    /// </summary>
    internal ScanBuilder WithGranuleMask(BlockMask? granted)
    {
        _granted = granted;
        return this;
    }

    private BlockMask? _granted;

    internal ScanBuilder(VortexFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        _file = file;
    }

    /// <summary>
    /// Adds <paramref name="paths"/> to the projection. Calling it twice unions the projections.
    /// </summary>
    /// <param name="paths">
    /// <c>.</c>-separated field names: <c>"id"</c>, <c>"payload.size"</c>.
    /// <b>A Vortex field name may itself contain a <c>.</c> or be empty</b> -- names such as
    /// <c>"a.b"</c> and <c>""</c> are legal -- so this overload cannot address every column and no
    /// escaping syntax is invented for it. Use
    /// <see cref="ProjectFields(ReadOnlySpan{int})"/> with
    /// <see cref="StructColumn.GetField(int)"/> for those.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="paths"/> or an element is null.</exception>
    /// <exception cref="ArgumentException">A path does not resolve against the file's schema.</exception>
    public ScanBuilder Project(params string[] paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return Project(new ReadOnlySpan<string>(paths));
    }

    /// <inheritdoc cref="Project(string[])"/>
    public ScanBuilder Project(ReadOnlySpan<string> paths)
    {
        for (int i = 0; i < paths.Length; i++)
        {
            ScanProjection.IncludePath(_file.DType, paths[i], Fields(), nameof(paths));
        }

        return this;
    }

    /// <summary>Adds root-level field indices to the projection, for callers that resolved names themselves.</summary>
    /// <param name="fieldIndices">0-based indices into the root struct's fields.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The file's root dtype is not a struct.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An index is outside the root struct.</exception>
    public ScanBuilder ProjectFields(ReadOnlySpan<int> fieldIndices)
    {
        if (fieldIndices.Length == 0)
        {
            return this;
        }

        DType schema = _file.DType;
        if (schema.IsDefault || schema.Kind != DTypeKind.Struct)
        {
            ScanThrow.NonStructRoot(nameof(fieldIndices));
        }

        int fieldCount = schema.FieldCount;
        FieldMaskBuilder builder = Fields();
        for (int i = 0; i < fieldIndices.Length; i++)
        {
            int field = fieldIndices[i];
            if ((uint)field >= (uint)fieldCount)
            {
                ScanThrow.FieldIndexOutOfRange(field, fieldCount, nameof(fieldIndices));
            }

            builder.IncludeField(field);
        }

        return this;
    }

    /// <summary>Restricts the scan to <paramref name="range"/>.</summary>
    /// <param name="range">The wanted rows, in file coordinates.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// The range is <b>intersected</b> with the file's rows rather than rejected: a caller asking
    /// for <c>RowRange.FromLength(0, 1_000_000)</c> of a 4096-row file gets 4096 rows, and one
    /// asking wholly past the end gets no batches. <see cref="RowRange"/>'s own constructor already
    /// rejects a negative or inverted range.
    /// </remarks>
    public ScanBuilder Rows(RowRange range)
    {
        if (_take is not null)
        {
            throw new InvalidOperationException(
                "A scan selects rows by range or by index list, not both.");
        }

        ThrowIfOrdered(nameof(Rows));

        _rows = range;
        _rowsSet = true;
        return this;
    }

    /// <summary>Caps the batch size, so a memory-constrained consumer is not at the writer's mercy.</summary>
    /// <param name="maxRows">The largest batch this scan may produce. Must be positive.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// <b>It caps; it does not set.</b> A scan with a filter, a take or an order is batched by the
    /// file's zone length, or <c>8192</c> when it has no zone map. Any other scan is batched by the
    /// window: as many zones as fit in the rows of a window, and never past the end of a chunk. A
    /// cap above that changes nothing.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRows"/> is not positive.</exception>
    public ScanBuilder WithMaxBatchRows(int maxRows)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);
        _maxBatchRows = maxRows;
        return this;
    }

    /// <summary>
    /// Sets the most rows a window of a chunk holds, <see cref="FlatLayoutReader.WindowRows"/> by
    /// default: a chunk larger than a window is decoded a window of whole batches at a time.
    /// </summary>
    /// <param name="rows">The most rows a window holds.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// A window changes what the scan holds decoded at once and never what it returns, so a small
    /// one is how a file of small chunks reaches the range decode of every encoding it carries.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="rows"/> is not positive.</exception>
    internal ScanBuilder WithWindowRows(int rows)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        _windowRows = rows;
        return this;
    }

    /// <summary>
    /// Keeps only the rows <paramref name="filter"/> evaluates to <c>true</c>.
    /// </summary>
    /// <param name="filter">The predicate; build it with <see cref="Expr"/>.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// <para>
    /// <b>The filter runs before the projection</b>: a column the
    /// filter names is read even when the caller did not project it, and is dropped from the batch
    /// afterwards. Calling this twice replaces the filter rather than combining the two - use
    /// <see cref="Expr.And"/>, which says what it means.
    /// </para>
    /// <para>
    /// Three-valued logic: a row is kept only when the predicate is <c>true</c>, so a
    /// row whose compared column is null is dropped by <c>x = 1</c> and by <c>x != 1</c> alike.
    /// </para>
    /// <para>
    /// A batch whose rows are all rejected is not produced at all; the scan moves to the next
    /// split. So a filtered scan yields fewer batches than an unfiltered one, not empty ones.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="filter"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The filter references a field the file's schema does not have, or compares a column against
    /// a constant of a kind no comparison relates to it.
    /// </exception>
    public ScanBuilder Where(VortexExpr filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        filter = Compute.FunctionFieldExpr.Ranges(filter);

        List<FieldExpr> paths = [];
        FieldsOf(filter, paths);

        // Resolved here rather than per batch, so a typo in a path is an error at build time with
        // the schema in hand, not an exception from inside an enumeration.
        FieldMaskBuilder probe = new FieldMaskBuilder();
        for (int i = 0; i < paths.Count; i++)
        {
            ScanProjection.IncludeField(_file.DType, paths[i], probe, nameof(filter));
        }

        // Same place, same reason, for the constants: a comparison the schema cannot make yields
        // no row, and an empty result reads like an empty file.
        FilterTypeCheck.Check(_file.DType, filter, nameof(filter));

        _filter = filter;
        _filterPaths = paths;
        return this;
    }

    /// <summary>
    /// Returns only the rows at <paramref name="rowIndices"/>.
    /// </summary>
    /// <param name="rowIndices">
    /// File row indices, in any order. Duplicates are collapsed and the order is not preserved:
    /// batches come out in file order, and reordering rows to match an arbitrary list would mean
    /// buffering the whole result.
    /// </param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// <para>
    /// The splits the list never touches are skipped before a single segment is registered, so a
    /// thousand scattered rows out of a billion read the splits those rows live in and nothing
    /// else.
    /// </para>
    /// <para>
    /// Mutually exclusive with <see cref="Rows(RowRange)"/>, which selects a contiguous range;
    /// composes with <see cref="Where(VortexExpr)"/>, which is applied to the taken rows.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">A row is negative or beyond the file.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Rows(RowRange)"/> was already set.</exception>
    public ScanBuilder Take(ReadOnlySpan<long> rowIndices)
    {
        if (_rowsSet)
        {
            throw new InvalidOperationException(
                "A scan selects rows by range or by index list, not both.");
        }

        ThrowIfOrdered(nameof(Take));
        _take = RowSelection.Create(rowIndices, _file.RowCount);
        return this;
    }

    /// <summary>
    /// As <see cref="Take(ReadOnlySpan{long})"/>, for rows their owner holds unchanged until the scan ends: a list that
    /// ascends, as the engine's own takes hand it, is read where it lies rather than copied.
    /// </summary>
    /// <param name="rowIndices">File row indices, in any order.</param>
    /// <returns>This builder.</returns>
    internal ScanBuilder TakeHeld(ReadOnlyMemory<long> rowIndices)
    {
        if (_rowsSet)
        {
            throw new InvalidOperationException(
                "A scan selects rows by range or by index list, not both.");
        }

        ThrowIfOrdered(nameof(Take));
        _take = RowSelection.Held(rowIndices, _file.RowCount);
        return this;
    }

    /// <summary>
    /// Delivers the rows in the key order of <paramref name="path"/> instead of file order.
    /// </summary>
    /// <param name="path">The key column, <c>.</c>-separated for a nested field.</param>
    /// <param name="descending">Whether the order is reversed, ties included.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// <para>
    /// The scan is driven by the column's key source -- the column itself when the file
    /// statistics say it is sorted, its <c>sorted.runs</c> index otherwise -- one window of
    /// <see cref="WithMaxBatchRows"/> entries at a time: each batch is in key order, consecutive
    /// batches are, and equal keys come in row order. The filter's conjuncts on the key column
    /// narrow the walk; the others prune as they always do. A source-less column is refused at the
    /// first <c>MoveNextAsync</c>, with a <see cref="VortexUnsupportedException"/> that names the
    /// policy that would have served.
    /// </para>
    /// <para>
    /// <b>A row whose key is null comes last, in both directions</b>: after every keyed row, in row
    /// order ascending and in reverse row order descending. No source holds it, so the scan reads
    /// those rows in file order once the walk is done, under the same filter. A merge of files in
    /// key order encodes its keys with nulls last in both directions to match, so a key-ordered
    /// file and a key-ordered merge of files agree.
    /// </para>
    /// <para>
    /// <b>What it costs</b> is the key's correlation with file order: a window of a sorted column
    /// is one contiguous read, while a window of runs over an uncorrelated column can touch a
    /// split per row. <see cref="ScanCounters.WindowSplits"/> reports which. It is the tool for a
    /// selective range or a top-k, not for ordering a whole uncorrelated column.
    /// </para>
    /// <para>
    /// Mutually exclusive with <see cref="Rows(RowRange)"/> and <see cref="Take"/>.
    /// <see cref="WithDegreeOfParallelism"/> applies within a window; windows are sequential.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="path"/> does not resolve against the file's schema.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Rows(RowRange)"/> or <see cref="Take"/> was already set.</exception>
    public ScanBuilder InKeyOrder(string path, bool descending = false)
    {
        Resolved(path);
        if (_rowsSet || _take is not null)
        {
            throw new InvalidOperationException(
                "A key-ordered scan walks its key source; it cannot also select rows by range or by index list.");
        }

        _orderPath = path;
        _orderComposite = null;
        _descending = descending;
        return this;
    }

    /// <summary>
    /// Delivers the rows in the order of a composite key, the tuple of <paramref name="paths"/>.
    /// </summary>
    /// <param name="paths">The key's columns, in key order; one path is <see cref="InKeyOrder(string, bool)"/>.</param>
    /// <param name="descending">Whether the order is reversed, ties included.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// Driven by the composite key's <c>sorted.runs</c> entry (<c>WritePolicy.ForKey</c>), whose keys
    /// are the row encoding of the tuple and whose order is bytewise: exactly the order a merge across
    /// files compares. The filter prunes and filters as for one column, but does not narrow the walk,
    /// since its conjuncts name columns and the walk is over tuples. <b>A row whose tuple holds a null
    /// is in no entry and is not delivered</b>: the row encoding sorts it inside its leading column's
    /// group, not after every keyed row, so it cannot come last the way a single column's null does
    /// without sorting every such row in memory.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="paths"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="paths"/> is empty, or a path does not resolve.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Rows(RowRange)"/> or <see cref="Take"/> was already set.</exception>
    public ScanBuilder InKeyOrder(IReadOnlyList<string> paths, bool descending = false)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            throw new ArgumentException("A key has at least one column.", nameof(paths));
        }

        if (paths.Count == 1)
        {
            return InKeyOrder(paths[0], descending);
        }

        foreach (string path in paths)
        {
            Resolved(path);
        }

        InKeyOrder(paths[0], descending);
        _orderComposite = [.. paths];
        return this;
    }

    private void ThrowIfOrdered(string method)
    {
        if (_orderPath is not null)
        {
            throw new InvalidOperationException(
                $"A key-ordered scan walks its key source; {method} cannot also select its rows.");
        }
    }

    /// <summary>
    /// Turns zone-map pruning on or off. On by default.
    /// </summary>
    /// <param name="enabled">Whether the scan may skip splits its zone maps rule out.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// Pruning never changes which rows a scan returns: it may never eliminate a row that full
    /// materialization would have returned, and that is the invariant the whole feature rests on.
    /// Turning it off is therefore a diagnostic, not a semantic: it is how the
    /// property test compares a pruned scan against an unpruned one, and how a caller who suspects
    /// a file's statistics can check.
    /// </remarks>
    public ScanBuilder WithPruning(bool enabled)
    {
        _prune = enabled;
        return this;
    }

    /// <summary>
    /// Turns the file's index directory on or off, leaving the zone maps alone. On by default.
    /// </summary>
    /// <param name="enabled">Whether the scan may consult the file's indexes.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// The same diagnostic as <see cref="WithPruning"/>, one layer down: an index is a hint and
    /// never changes which rows a scan returns, so a scan with indexes
    /// on and the same scan with them off are the equivalence test every index kind is held to.
    /// </remarks>
    public ScanBuilder WithIndexes(bool enabled)
    {
        _indexes = enabled;
        return this;
    }

    /// <summary>
    /// The degree every scan starts from when it does not ask for one. Defaults to <c>1</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without this, a host that wants concurrency has to call
    /// <see cref="WithDegreeOfParallelism"/> at every call site, and nothing obliges it to: one
    /// forgotten site and that scan is sequential, one careless site and it is not. This is the
    /// setting made once, in the place a host configures things — the server-side half of what an
    /// engine spells <c>MAXDOP</c>, where the per-scan call is the query-side half and wins.
    /// </para>
    /// <para>
    /// <b>It is a default and not a total.</b> Ten concurrent scans at a default of four may have
    /// forty splits in flight between them; this bounds one scan, not the process. Bounding the
    /// process would mean scans waiting on each other through a shared gate, which is a different
    /// contract and is not offered here.
    /// </para>
    /// <para>
    /// Read once, when a <see cref="ScanBuilder"/> is constructed, so changing it never disturbs a
    /// builder already made or an enumeration already running. Setting it from one thread while
    /// another builds a scan is safe and leaves that scan with either value.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public static int DefaultDegreeOfParallelism
    {
        get => Volatile.Read(ref s_defaultDegree);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            Volatile.Write(ref s_defaultDegree, value);
        }
    }

    /// <summary>Opts in to decoding independent splits concurrently.</summary>
    /// <param name="degree">How many splits may decode at once. Must be positive.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// <para>
    /// Overrides <see cref="DefaultDegreeOfParallelism"/>, which is <c>1</c> unless the host has
    /// set it: a library must not appropriate the host's thread pool. Each concurrent split gets
    /// its <b>own</b> <see cref="Vorticity.Arrays.ScanContext"/> with its own arenas; nothing is
    /// shared. Batches are still delivered in row order.
    /// </para>
    /// <para>
    /// I/O concurrency is separate and always on: one <c>ReadManyAsync</c> per batch issues
    /// overlapping reads whatever this is set to. A degree above 1 allocates a task per split,
    /// which the degree-1 path does not.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="degree"/> is not positive.</exception>
    public ScanBuilder WithDegreeOfParallelism(int degree)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(degree);
        _degree = degree;
        return this;
    }

    /// <summary>Compiles the scan and returns its batches.</summary>
    /// <returns>
    /// A re-enumerable sequence: every <c>GetAsyncEnumerator</c> call starts a fresh scan with its
    /// own <see cref="Vorticity.Arrays.ScanContext"/>.
    /// </returns>
    /// <remarks>
    /// The layout tree is parsed here, once, and shared by every enumerator this call produces: it
    /// is immutable after parsing and therefore safe for concurrent scans.
    /// </remarks>
    /// <exception cref="VortexFormatException">The file's layout tree is malformed.</exception>
    public IAsyncEnumerable<RecordBatch> ExecuteAsync() => BatchesAsync(excluded: null);

    /// <summary>
    /// The batches of a key-ordered scan without <paramref name="rows"/>, whose entries it skips as
    /// it walks its key source. The rows whose key is null, which no source holds and a key-ordered
    /// scan otherwise delivers last, are then the caller's to deliver, since only the caller knows
    /// which of them are gone: the rows a dataset deleted from the file without rewriting it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The scan has no key order.</exception>
    internal IAsyncEnumerable<RecordBatch> ExecuteExcludingAsync(IRowExclusion rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return _orderPath is not null
            ? BatchesAsync(rows)
            : throw new InvalidOperationException(
                "Only a key-ordered scan leaves rows out by itself; a scan in file order delivers every row it reads, and its caller filters them.");
    }

    private IAsyncEnumerable<RecordBatch> BatchesAsync(IRowExclusion? excluded)
    {
        IAsyncEnumerable<RecordBatch> scan = WholeAsync(excluded, out BatchAsyncEnumerable batches);
        batches.Granules = _granules;
        IReadOnlyDictionary<string, string[]>? filtered = FilterOnlyKeys();
        // The zones of the columns read through functions, which the file keeps from the first scan that loaded them.
        ZoneKeyReads.Request? zoned = _keepEncodings && _orderPath is null ? _zoneKeys : null;
        if (zoned is not null && ZoneKeyReads.TryHeld(_file, zoned, _filter, _granules is not null, out ZoneKeyReads? held))
        {
            batches.ZoneKeys = held;
            zoned = null;
        }

        return _variantKeys is not null || filtered is not null || zoned is not null
            ? new KeyedBatches(scan, batches, _file, _variantKeys, filtered, zoned, _granules is not null, _filter, _metrics, _question)
            : scan;
    }

    /// <summary>
    /// The rows of the scan with its shredded variant columns handed back as their shredding holds them, and of their keys
    /// those <paramref name="keys"/> names alone decoded, every key for null (<see cref="Arrays.ScanContext.ApartKeys"/>): a
    /// census's read of a part of the rows, whose directory says which keys they hold. Its typed columns' values, or which
    /// rows hold one alone, as <paramref name="read"/> says.
    /// </summary>
    internal IAsyncEnumerable<RecordBatch> ApartAsync(Types.Variants.ApartKeys? keys, ApartVariants read = ApartVariants.Values)
    {
        IAsyncEnumerable<RecordBatch> scan = WholeAsync(excluded: null, out BatchAsyncEnumerable batches);
        batches.Granules = _granules;

        // A census's own read of a part of the rows, its blocks named by a mask at most and no filter of its own: its
        // enumerator told, where a flag on every scan's enumerable made each scan's allocation 8 bytes more.
        return (ReferenceEquals(scan, batches) || scan is LiveBatches) && _variantKeys is null
            ? new ApartBatches(batches, (scan as LiveBatches)?.Live, keys, read)
            : throw new InvalidOperationException("A read of variants as their shredding holds them takes no filter, take or keys of its own.");
    }

    /// <summary>
    /// Hands the scan's shredded variant columns to its consumer as their shredding holds them, for a census of their paths
    /// (<see cref="Types.Variants.ApartCensus"/>), when its filter reads no variant column, which it reads put back together.
    /// </summary>
    /// <returns>This builder.</returns>
    internal ScanBuilder ForCensus()
    {
        _variantsApart = (_filterPaths ?? []).TrueForAll(path => !ReadsVariant(path)) ? ApartVariants.Presence : ApartVariants.None;
        return this;
    }

    /// <summary>The batches of a scan whose shredded variants are handed back as their shredding holds them (<see cref="Arrays.ScanContext.VariantsApart"/>).</summary>
    private sealed class ApartBatches(BatchAsyncEnumerable batches, BlockMask? live, Types.Variants.ApartKeys? keys, ApartVariants read) : IAsyncEnumerable<RecordBatch>
    {
        public IAsyncEnumerator<RecordBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            BatchAsyncEnumerator enumerator = (BatchAsyncEnumerator)(
                live is null ? batches.GetAsyncEnumerator(cancellationToken) : batches.ScanAsync(live, cancellationToken));
            enumerator.VariantsApart = read;
            enumerator.FewRowsOfChunks = true;
            if (keys is not null)
            {
                enumerator.ApartKeys = keys;
            }

            return enumerator;
        }
    }

    /// <summary>
    /// The keys of the variant columns the filter alone reads through top-level keys, those the projection reads whole: what
    /// the filter's own pass reads them through (<see cref="Indexes.VariantKeyReads"/>); null for none, and for a file of no
    /// variant column or a filter whose paths all lie in columns the scan reads by keys, with nothing made.
    /// </summary>
    private IReadOnlyDictionary<string, string[]>? FilterOnlyKeys()
    {
        VariantPathSeeker seeker = new VariantPathSeeker(_variantKeys);
        if (_filter is null || !HoldsVariant(_file.DType) || VisitFields(_filter, ref seeker) || Indexes.VariantKeyReads.Of([], _filter) is not { } asked)
        {
            return null;
        }

        Dictionary<string, string[]>? filtered = null;
        foreach ((string column, string[] keys) in asked)
        {
            if (_variantKeys?.ContainsKey(column) != true)
            {
                (filtered ??= new Dictionary<string, string[]>(StringComparer.Ordinal))[column] = keys;
            }
        }

        return filtered;

        static bool HoldsVariant(DType schema)
        {
            for (int f = 0; schema.Kind == DTypeKind.Struct && f < schema.FieldCount; f++)
            {
                if (schema.GetField(f).Kind == DTypeKind.Variant)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// A walk of a filter's columns that stops at the first path into a variant the scan does not read by keys already
    /// (<paramref name="keyed"/>): none met, it walks them all.
    /// </summary>
    private readonly struct VariantPathSeeker(IReadOnlyDictionary<string, string[]>? keyed) : IFieldVisitor
    {
        public bool Visit(FieldExpr field) => field is not Compute.VariantFieldExpr path || keyed?.ContainsKey(path.Column.Path) == true;
    }

    /// <summary>
    /// A scan whose variant columns are read through some shredded keys alone, by the scan or by its filter's own pass, or
    /// whose columns read through functions alone are taken from their zones where they give a split's values: the file's
    /// path maps and those zones are read once, before its first batch, and the lanes told which chunks they read by keys
    /// and which columns their splits take from the zones.
    /// </summary>
    private sealed class KeyedBatches(
        IAsyncEnumerable<RecordBatch> scan, BatchAsyncEnumerable batches, VortexFile file,
        IReadOnlyDictionary<string, string[]>? keys, IReadOnlyDictionary<string, string[]>? filtered,
        ZoneKeyReads.Request? zoned, bool byGranules, VortexExpr? filter, ScanCounters? metrics, Indexes.QuestionReads? question)
        : IAsyncEnumerable<RecordBatch>
    {
        public async IAsyncEnumerator<RecordBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            if (keys is not null || filtered is not null)
            {
                batches.VariantKeys ??= await Indexes.VariantKeyReads.LoadAsync(file, keys, filtered, cancellationToken, question).ConfigureAwait(false);
            }

            if (zoned is not null)
            {
                batches.ZoneKeys ??= await ZoneKeyReads.LoadAsync(file, zoned, filter, byGranules, metrics, cancellationToken).ConfigureAwait(false);
            }

            await foreach (RecordBatch batch in scan.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }
        }
    }

    /// <summary>The scan's batches, its variants read whole until <see cref="KeyedBatches"/> says otherwise; <paramref name="batches"/> the split reader under them.</summary>
    private IAsyncEnumerable<RecordBatch> WholeAsync(IRowExclusion? excluded, out BatchAsyncEnumerable batches)
    {
        // Parsed at most once per open file rather than once per scan: the tree is a function of
        // the file's bytes and nothing else.
        LayoutTree tree = _file.LayoutTree;
        ScanProjection keep = _fields is null ? ScanProjection.All : ScanProjection.Create(_fields.Build());

        // Filter first, projection second: the scan reads the union so the filter has its columns,
        // and the enumerator trims back down to `keep` once the filter has decided.
        ScanProjection read = _filter is null ? keep : Union(keep, _filterPaths!);
        (RowRange rows, long natural, long cap) = Frame(tree);
        SplitPlan plan = SplitPlan.Compute(tree, rows, read.RootMask, cap, _windowRows);

        batches = new BatchAsyncEnumerable(
            _file, tree, read, keep, plan, _degree, _filter, _take, _metrics, _reverse && _orderPath is null, _question)
        {
            Account = _account,
            Prefetch = _prefetch,
            ConsumerHoldsLane = _consumerLane,
            Handover = _handover,
            Compact = _compact,
            KeepEncodings = _keepEncodings,
            SinkDecodes = _sinkDecodes,
            VariantsApart = _variantsApart,
            WidenRows = _orderPath is null && !_reverse ? (int)Capped(WindowBatch(natural)) : 0,
        };

        if (_orderPath is not null)
        {
            IAsyncEnumerable<RecordBatch>? nulls = excluded is null && _orderComposite is null && MayBeNull(_orderPath)
                ? NullKeysAsync(tree, rows, keep, cap)
                : null;
            return new KeyOrderedBatches(
                batches, _filter, _orderPath, _orderComposite, _descending, _prune, _indexes, (int)cap, nulls)
            {
                Excluded = excluded,
                InRowOrder = excluded is null ? (left, live, held) => InRowOrderAsync(tree, left, read, keep, live, held) : null,
            };
        }

        // Only a filtered scan pays for the skip-empty wrapper, so an unfiltered one keeps the
        // per-batch allocation figure the allocation tests pin.
        // The wrapper exists for the filter's own two jobs -- prune before reading, skip emptied
        // batches after -- and a take needs the second of them too: a split whose wanted rows are
        // all it holds still produces a batch, but one gathered down to nothing must not.
        if (_filter is null && _take is null)
        {
            // A mask with no filter is an aggregation's: the blocks its zone maps answered, which
            // no split reads; or the blocks a caller's structures leave, which alone are read, a
            // split a block (Frame), so that none reads a row of a block they leave out. Read whole,
            // the rest of a dataset object's granules its statistics answered was counted twice.
            BlockMask? live = _pruned ? _live : null;
            if (_granted is { } granted)
            {
                live = live is null ? granted : Both(live, granted);
            }

            return live is not null ? new LiveBatches(batches, live) : batches;
        }

        return new FilteredBatches(batches, _filter, _prune, _indexes, rows) { Refined = _pruned, Live = _live, Granted = _granted, Question = _question };
    }

    /// <summary>The blocks both <paramref name="first"/> and <paramref name="second"/> keep, a mask of its own.</summary>
    private static BlockMask Both(BlockMask first, BlockMask second)
    {
        BlockMask both = new BlockMask(first.RowCount, first.BlockRows);
        both.Keep(first.Words);
        if (second.BlockRows == first.BlockRows && second.BlockCount == first.BlockCount)
        {
            both.Keep(second.Words);
        }

        return both;
    }

    /// <summary>The batches of an unfiltered scan that reads only the splits a mask keeps.</summary>
    private sealed class LiveBatches(BatchAsyncEnumerable batches, BlockMask live) : IAsyncEnumerable<RecordBatch>
    {
        internal BlockMask Live => live;

        public IAsyncEnumerator<RecordBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            batches.ScanAsync(live, cancellationToken);
    }

    /// <summary>Hands the scan a sink it adds its counters to as it runs.</summary>
    /// <param name="metrics">The caller's sink; a fresh one per fresh count.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// Every enumerator started from this builder adds to the same object, so a scan run twice
    /// reports the sum. What it counts is what <see cref="ExplainAsync"/> planned: the segments
    /// and bytes asked of the source, the values the flat reader materialized, the batches and
    /// rows produced -- the same quantities, once the scan has actually run.
    /// </remarks>
    public ScanBuilder WithMetrics(ScanCounters metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        _metrics = metrics;
        return this;
    }

    /// <summary>
    /// The most bytes one split of this scan asks of its source: the segments it registers, summed, the
    /// largest over the splits of the plan. A split read ahead holds at most that, over a source that
    /// copies what it reads. The layout is walked, and nothing is read.
    /// </summary>
    /// <remarks>
    /// Every split of a span between two boundaries of the plan registers the chunks the span lies in, whole, so one split
    /// a span says what all of them ask: a day's object cut into 132 000 splits holds a few hundred spans. A list layout
    /// under the projection registers its offsets by the split's own rows, which its chunks do not bound, and is walked
    /// split by split.
    /// </remarks>
    internal long LargestSplitBytes() => LargestSplitBytes(ahead: false);

    /// <summary>
    /// The same; with <paramref name="ahead"/>, for a read ahead of the splits, 0 when the first reads what every other does:
    /// the scan has one split at most (<see cref="SplitPlan.IsOne"/>), or all of them lie in one span and none reads its
    /// granules alone.
    /// </summary>
    private long LargestSplitBytes(bool ahead)
    {
        LayoutTree tree = _file.LayoutTree;
        ScanProjection keep = _fields is null ? ScanProjection.All : ScanProjection.Create(_fields.Build());
        ScanProjection read = _filter is null ? keep : Union(keep, _filterPaths!);
        (RowRange rows, _, long cap) = Frame(tree);
        SplitPlan plan = SplitPlan.Compute(tree, rows, read.RootMask, cap, _windowRows);
        LayoutNode root = tree.Root;
        LayoutReader reader = LayoutReaderTable.Require(in root);
        FieldMask mask = read.RootMask;
        bool bySpan = !RegistersByRows(in root, in mask);
        if (ahead && (plan.IsOne || (bySpan && plan.BoundaryCount <= 2 && _granules is null)))
        {
            return 0;
        }

        SplitCursor cursor = plan.CreateCursor();
        IO.SegmentRequestSet segments = new IO.SegmentRequestSet();
        long largest = 0;
        try
        {
            for (int span = 0; ; span++)
            {
                RowRange split;
                if (bySpan)
                {
                    if (span + 1 >= plan.BoundaryCount)
                    {
                        break;
                    }

                    // The span's first split, cut as the cursor cuts it.
                    long start = plan.BoundaryAt(span);
                    long end = plan.BoundaryAt(span + 1);
                    if (end <= start)
                    {
                        continue;
                    }

                    split = new RowRange(start, start + SplitCursor.SubSize(end - start, plan.MaxRows));
                }
                else if (!cursor.TryNext(out split))
                {
                    break;
                }

                reader.RegisterSegments(in root, split, in mask, segments);
                long bytes = 0;
                for (int i = 0; i < segments.Count; i++)
                {
                    bytes += segments.GetSpec(i).Length;
                }

                largest = Math.Max(largest, bytes);
                segments.Release();
            }
        }
        finally
        {
            segments.Dispose();
        }

        return largest;
    }

    /// <summary>
    /// The segments of <paramref name="ranges"/>, the rows <paramref name="lanes"/> lanes at once run this scan over, read ahead
    /// for all of them together (<see cref="SegmentsAhead"/>), <paramref name="places"/> windows at most; null over a source that
    /// makes no round trip, and when its windows are not worth it.
    /// </summary>
    internal SegmentsAhead? ReadsAhead(
        ReadOnlySpan<RowRange> ranges, int lanes, int places, BlockMask? live, ReadAheadPool? pool, CancellationToken cancellationToken)
    {
        if (_file.Source.CostsNoRoundTrip || _take is not null || _orderPath is not null || _reverse || _granules is not null
            || _variantKeys is not null || _zoneKeys is not null || FilterOnlyKeys() is not null)
        {
            return null;
        }

        LayoutTree tree = _file.LayoutTree;
        ScanProjection keep = _fields is null ? ScanProjection.All : ScanProjection.Create(_fields.Build());
        ScanProjection read = _filter is null ? keep : Union(keep, _filterPaths!);
        (RowRange rows, _, long cap) = Frame(tree);
        SplitPlan plan = SplitPlan.Compute(tree, rows, read.RootMask, cap, _windowRows);
        FieldMask mask = read.RootMask;
        return SegmentsAhead.Serves(tree, in mask, plan, granules: false)
            ? new SegmentsAhead(_file, tree, in mask, plan, ranges, lanes, places, live, take: null, forRows: false, pool, cancellationToken)
            {
                Account = _account ?? QueryMemoryBudget.Of(_file.Session).Account,
            }
            : null;
    }

    /// <summary>
    /// The first segments this scan asks of its source, or with <paramref name="terminal"/> a count of its rows, or the
    /// extreme of <paramref name="extreme"/> among them when it is given, to be read ahead of the lane that runs it: those of
    /// the splits its zone maps leave, up to <paramref name="most"/> bytes or one split's. Null when no cache lies between the
    /// file and its store to keep them, when it holds them all, and for a scan whose splits do not say what it reads: a take, a
    /// key order, an exact index, variants, whose keys are read apart, columns taken from their zones, granules a scan of rows
    /// reads apart, and an extreme over several spans, which starts by the best.
    /// </summary>
    /// <remarks>
    /// What the scan prunes by is read for it here, and found by the scan as it finds the segments: in the file's tail or the
    /// cache. Nothing is decoded but the zone maps, twice then, some tens of microseconds against a round trip.
    /// </remarks>
    internal async ValueTask<FirstReads?> FirstReadsAsync(long most, bool terminal, string? extreme, CancellationToken cancellationToken)
    {
        if (_take is not null || _orderPath is not null || _reverse || _zoneKeys is not null || (terminal && _filter is null)
            || !SessionReader.Keeps(_file.Source))
        {
            return null;
        }

        LayoutTree tree = _file.LayoutTree;
        ScanProjection keep = _fields is null ? ScanProjection.All : ScanProjection.Create(_fields.Build());
        ScanProjection read = _filter is null ? keep : terminal ? Only(_filterPaths, extreme is null ? null : Resolved(extreme)) : Union(keep, _filterPaths!);
        FieldMask mask = read.RootMask;
        if (_file.DType.Kind != DTypeKind.Struct || ReadsVariant(in mask)
            || (_filter is not null && _prune && await Keys.ExactCover.ExistsAsync(_file, _filter, extreme, _indexes, cancellationToken).ConfigureAwait(false)))
        {
            return null;
        }

        // The splits and the pruning are the scan's own: a segment it asks for under another range is another segment.
        (RowRange rows, _, long cap) = Frame(tree);
        SplitPlan plan = terminal ? SplitPlan.Compute(tree, rows, in mask, cap) : SplitPlan.Compute(tree, rows, in mask, cap, _windowRows);
        if (extreme is not null && plan.BoundaryCount > 2)
        {
            return null;
        }

        Compute.ZonePruningPlan.PruningPlan pruning = _filter is not null && _prune
            ? await Compute.ZonePruningPlan
                .PlanAsync(_file, tree, _filter, cancellationToken, steps: null, metrics: null, _indexes, proofs: terminal && extreme is null, question: _question)
                .ConfigureAwait(false)
            : default;
        if (extreme is not null && (_tiers & TerminalTiers.ZoneBounds) != 0)
        {
            // An extreme weighs its splits by its own column's zones, which it finds held.
            await Compute.ZonePruningPlan.PlanAsync(_file, tree, Expr.IsNotNull(Expr.Field(extreme)), cancellationToken, steps: null).ConfigureAwait(false);
        }

        BlockMask? live = _granted is null ? pruning.Live : pruning.Live is null ? _granted : Both(pruning.Live, _granted);
        Compute.ZonePruner? zones = terminal && extreme is null && (_tiers & TerminalTiers.FullBlock) != 0 ? pruning.Zones : null;
        IO.SegmentRequestSet segments = new IO.SegmentRequestSet();
        try
        {
            segments.Granules = _granules is { } geometry ? new Indexes.GranulePlans(geometry, _file, null, live, rows) : null;
            LayoutNode root = tree.Root;
            LayoutReader reader = LayoutReaderTable.Require(in root);
            SplitCursor cursor = plan.CreateCursor();
            long bytes = 0;
            for (int asked = 0; bytes < most && cursor.TryNext(out RowRange split);)
            {
                if (live is not null && !live.AnyLive(split))
                {
                    if (_granules is not null && !terminal)
                    {
                        return null;
                    }

                    continue;
                }

                if (zones is not null && Proves(zones, split))
                {
                    continue;
                }

                reader.RegisterSegments(in root, split, in mask, segments);
                for (; asked < segments.Count; asked++)
                {
                    Serialization.Schemas.SegmentSpec spec = segments.GetSpec(asked);
                    bytes += _file.Holds(in spec) ? 0 : spec.Length;
                }
            }

            VortexFile.FillFromTail(_file.Segments, segments);
            long unheld = SessionReader.Unheld(_file.Source, segments);
            if (unheld == 0)
            {
                return null;
            }

            FirstReads first = new FirstReads(_file.Segments, segments, unheld);
            segments = null!;
            return first;
        }
        finally
        {
            segments?.Dispose();
        }
    }

    /// <summary>Whether <paramref name="mask"/> reads a variant column of the file.</summary>
    private bool ReadsVariant(in FieldMask mask)
    {
        DType schema = _file.DType;
        for (int field = 0; field < schema.FieldCount; field++)
        {
            if (mask.Includes(field) && schema.GetField(field).Kind == DTypeKind.Variant)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a split of <paramref name="node"/> under <paramref name="mask"/> can register other segments than the split
    /// beside it in the same span: a list layout's offsets and validity are registered by the split's rows, and so is any
    /// layout this build does not walk. Flat, chunked, struct, dictionary and zoned layouts register their chunks whole.
    /// </summary>
    internal static bool RegistersByRows(in LayoutNode node, in FieldMask mask)
    {
        switch (node.Encoding)
        {
            case LayoutEncodingId.Flat:
                return false;

            case LayoutEncodingId.Chunked:
                for (int i = 0; i < node.ChildCount; i++)
                {
                    LayoutNode chunk = node.GetChild(i);
                    if (chunk.Encoding != LayoutEncodingId.Flat && RegistersByRows(in chunk, in mask))
                    {
                        return true;
                    }
                }

                return false;

            case LayoutEncodingId.Struct:
                DType dtype = node.DType;
                int validity = !dtype.IsDefault && dtype.IsNullable ? 1 : 0;
                if (dtype.IsDefault || dtype.Kind != DTypeKind.Struct || node.ChildCount != dtype.FieldCount + validity)
                {
                    return true;
                }

                FieldMask all = FieldMask.All;
                if (validity == 1)
                {
                    LayoutNode valid = node.GetChild(0);
                    if (RegistersByRows(in valid, in all))
                    {
                        return true;
                    }
                }

                int selected = mask.SelectedCount(dtype.FieldCount);
                for (int s = 0; s < selected; s++)
                {
                    LayoutNode child = node.GetChild(mask.SelectedField(s) + validity);
                    FieldMask childMask = mask.SelectedMask(s);
                    if (RegistersByRows(in child, in childMask))
                    {
                        return true;
                    }
                }

                return false;

            case LayoutEncodingId.Dict:
            case LayoutEncodingId.Zoned:
            case LayoutEncodingId.Stats:
                FieldMask whole = FieldMask.All;
                for (int i = 0; i < node.ChildCount; i++)
                {
                    LayoutNode child = node.GetChild(i);
                    if (RegistersByRows(in child, in whole))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return true;
        }
    }

    /// <summary>
    /// The blocks this scan's rows touch, as its plan counts them: arithmetic on its rows when every row is wanted, and a
    /// walk of its splits, registering nothing, under a take.
    /// </summary>
    internal long TouchedBlocks()
    {
        LayoutTree tree = _file.LayoutTree;
        (RowRange rows, long natural, long cap) = Frame(tree);
        if (rows.IsEmpty)
        {
            return 0;
        }

        long blockRows = Math.Max(natural, 1);
        if (_take is null)
        {
            return ((rows.End - 1) / blockRows) - (rows.Start / blockRows) + 1;
        }

        ScanProjection keep = _fields is null ? ScanProjection.All : ScanProjection.Create(_fields.Build());
        SplitPlan plan = SplitPlan.Compute(tree, rows, keep.RootMask, cap, _windowRows);
        BlockTally touched = new BlockTally(blockRows);
        SplitCursor cursor = plan.CreateCursor();
        long blocks = 0;
        while (cursor.TryNext(out RowRange split))
        {
            if (_take.Touches(split))
            {
                blocks += touched.Add(split, _take);
            }
        }

        return blocks;
    }

    /// <summary>
    /// The plan of this scan without executing it: splits and blocks, what each structure prunes,
    /// the segments and bytes the live splits would read, against the file; without
    /// <paramref name="analyze"/>, from the layout and the file statistics alone, every block they
    /// do not rule out taken as live, no structure read (spec B, 7).
    /// </summary>
    /// <param name="analyze">Whether to read the structures the scan would consult: zone maps, indexes, a sorted column.</param>
    /// <param name="cancellationToken">Cancels the one read this makes.</param>
    /// <returns>The plan.</returns>
    /// <remarks>
    /// The same planning the scan does before its first batch, stopped before any data segment
    /// is read: the layout tree, the split plan under the read projection, the mask of live blocks
    /// refined by every structure the file carries (the zone maps are read for that, one segment
    /// per filtered column, as the scan itself reads them), then a walk of the splits the cursor
    /// would produce, registering the live ones into one request set -- which is how the segments
    /// come out distinct and their bytes summed once. Nothing is decoded. Whether an index earns
    /// its bytes is answered by this and <see cref="WithMetrics"/> together: what it would cost,
    /// and what it did.
    /// </remarks>
    public async System.Threading.Tasks.ValueTask<ScanExplanation> ExplainAsync(
        bool analyze, System.Threading.CancellationToken cancellationToken = default)
    {
        LayoutTree tree = _file.LayoutTree;
        ScanProjection keep = _fields is null ? ScanProjection.All : ScanProjection.Create(_fields.Build());
        ScanProjection read = _filter is null ? keep : Union(keep, _filterPaths!);
        (RowRange rows, long natural, long cap) = Frame(tree);
        SplitPlan plan = SplitPlan.Compute(tree, rows, read.RootMask, cap, _windowRows);

        // Each structure is credited with the blocks it pruned among those the scan's rows reach, so
        // that the blocks, the live ones and what each structure pruned add up.
        List<PruningStep> steps = [];
        Compute.ZonePruningPlan.PruningPlan pruning = analyze && _filter is not null && _prune
            ? await Compute.ZonePruningPlan
                .PlanAsync(_file, tree, _filter, cancellationToken, steps, metrics: null, _indexes, Scope(tree, rows, natural), proofs: true)
                .ConfigureAwait(false)
            : default;
        Compute.BlockMask? live = pruning.Live;
        Compute.ZonePruner? zones = (_tiers & TerminalTiers.FullBlock) != 0 ? pruning.Zones : null;
        int splitsPruned = 0;
        int splitsProven = 0;

        // What the scan's first step does after the pruning: ask the filter's exact source, when
        // it has one, for the rows it proves, unless the zone maps already show they cannot fit a
        // batch. When they fit, the scan reads the splits holding them and nothing else.
        (RowSelection? proven, string? structure, ScanCounters? probe) = analyze
            ? await ProbeAsync(rows, natural, plan, pruning, cancellationToken).ConfigureAwait(false)
            : (null, null, null);

        // Counted over the splits the scan's rows touch, as the scan counts what it decodes and
        // prunes: a range or a take covers the blocks it reaches, not the file's, and a block is
        // live by its own verdict, not by that of a split it shares with a live block.
        long blockRows = live?.BlockRows ?? natural;
        BlockTally touched = new BlockTally(blockRows);
        BlockTally zoned = new BlockTally(blockRows);
        BlockTally survived = new BlockTally(blockRows);
        long blocks = 0;
        long zoneLiveBlocks = 0;
        long liveBlocks = 0;

        // A key-ordered scan walks its key source over the key column: a sorted column is decoded
        // zone by zone from the segments the scan itself reads, through what the scan holds, so
        // they are registered with the scan's own; and opening it reads the column's zone map when
        // the filter's pruning did not read it already, which the scan counts as it does.
        Compute.ZoneColumn? keyZones = null;
        ScanCounters? orderCost = null;
        FieldMask walk = read.RootMask;
        if (_orderPath is not null && _orderComposite is null && Keys.KeyCursorBuilder.StatedSorted(_file, _orderPath))
        {
            walk = Union(read, [Expr.Field(_orderPath)]).RootMask;
            keyZones = pruning.Zones?.Column(_orderPath);
            if (keyZones is null && analyze)
            {
                orderCost = new ScanCounters();
                keyZones = (await Compute.ZonePruningPlan
                    .PlanAsync(_file, tree, Expr.IsNotNull(Expr.Field(_orderPath)), cancellationToken, steps: null, orderCost)
                    .ConfigureAwait(false)).Zones?.Column(_orderPath);
            }
        }

        // The columns the scan takes from their zones where they give a split's values, whose zones it reads first and whose
        // segments those splits do not register, as the scan does.
        ScanCounters? zoneCost = null;
        ZoneKeyReads? zoneKeys = null;
        if (analyze && _keepEncodings && _orderPath is null && _zoneKeys is { } keyed)
        {
            zoneCost = new ScanCounters();
            zoneKeys = await ZoneKeyReads.LoadAsync(_file, keyed, _filter, _granules is not null, zoneCost, cancellationToken).ConfigureAwait(false);
        }

        int splits = 0;
        int zoneLiveSplits = 0;
        int liveSplits = 0;
        IO.SegmentRequestSet segments = new IO.SegmentRequestSet();
        try
        {
            segments.ZoneKeys = zoneKeys;
            LayoutNode root = tree.Root;
            LayoutReader reader = LayoutReaderTable.Require(in root);
            FieldMask mask = walk;
            SplitCursor cursor = plan.CreateCursor();
            while (cursor.TryNext(out RowRange split))
            {
                splits++;
                if (_take is not null && !_take.Touches(split))
                {
                    continue;
                }

                blocks += touched.Add(split, _take);
                zoneLiveBlocks += zoned.Add(split, _take, live);
                if (live is not null && !live.AnyLive(split))
                {
                    splitsPruned++;
                    continue;
                }

                zoneLiveSplits++;
                if (zones is not null && Proves(zones, split))
                {
                    splitsProven++;
                }

                if (proven is not null && !proven.Touches(split))
                {
                    continue;
                }

                // The rows an exact index proved are read without the mask, as the scan reads them.
                liveSplits++;
                liveBlocks += proven is null ? survived.Add(split, _take, live) : survived.Add(split, _take, proven: proven);
                reader.RegisterSegments(in root, split, in mask, segments);
            }

            if (structure is not null)
            {
                steps.Add(new PruningStep(
                    structure, checked((int)(zoneLiveBlocks - liveBlocks)), checked((int)probe!.SegmentRequests), probe.BytesRequested));
            }

            // The data segments of the live splits, plus what consulting each structure cost:
            // the same asking the metrics count, so that plan and outcome are one quantity. A
            // segment the scan holds is asked for once, so the distinct ones are what it asks for.
            int toRead = ScanCounters.Unread(segments, _file.Segments, out long bytes);

            for (int i = 0; i < steps.Count; i++)
            {
                toRead += steps[i].SegmentsRead;
                bytes += steps[i].BytesRead;
            }

            if (orderCost is not null)
            {
                toRead += checked((int)orderCost.SegmentRequests);
                bytes += orderCost.BytesRequested;
            }

            if (zoneCost is not null)
            {
                toRead += checked((int)zoneCost.SegmentRequests);
                bytes += zoneCost.BytesRequested;
            }

            // The whole file-level answer: the statistics, then the file filters when indexes are on.
            bool fileMayMatch = _filter is null
                || (_indexes && analyze
                    ? await _file.MayMatchAsync(_filter, cancellationToken).ConfigureAwait(false)
                    : Compute.FileStatisticsPruner.MayMatch(_file, _filter));
            // The exact cover, the first tier a count takes: a scan whose cover holds a batch or
            // fewer reads those rows and evaluates nothing.
            CountExplanation? count = null;
            if (_filter is not null)
            {
                (bool exact, long covered) = analyze ? await ExactAsync(pruning.Zones, cancellationToken).ConfigureAwait(false) : (false, 0L);
                count = new CountExplanation(exact, covered, splitsPruned, splitsProven, zoneLiveSplits - splitsProven);
            }

            OrderExplanation? order = _orderPath is null ? null
                : analyze ? await OrderAsync(keyZones, cancellationToken).ConfigureAwait(false)
                : new OrderExplanation(
                    _orderComposite is null ? _orderPath : "(" + string.Join(", ", _orderComposite) + ")",
                    _orderComposite is null && Keys.KeyCursorBuilder.StatedSorted(_file, _orderPath) ? KeySourceKind.SortedColumn : KeySourceKind.None,
                    0, 0, null, 0, _descending);
            return new ScanExplanation(
                _take?.Count ?? rows.Length, blockRows, checked((int)blocks), checked((int)liveBlocks), steps, splits, liveSplits,
                proven?.Count ?? 0, toRead, bytes, _file.FileLength, fileMayMatch)
            {
                Count = count,
                Order = order,
            };
        }
        finally
        {
            segments.Dispose();
        }
    }

    /// <summary>What <c>TerminalScan</c>'s full-block proof would decide of a split.</summary>
    private bool Proves(Compute.ZonePruner zones, RowRange split)
    {
        if (_take is null)
        {
            return zones.TryCount(split, out _);
        }

        Compute.RangeVerdict verdict = zones.Verdict(split);
        return verdict.IsAllTrue || verdict.IsNoneTrue;
    }

    /// <summary>
    /// The blocks the scan's rows reach, as a mask over blocks of the natural size: those the range
    /// overlaps, or those holding a taken row; null when the scan covers the whole file.
    /// </summary>
    private BlockMask? Scope(LayoutTree tree, RowRange rows, long natural)
    {
        if (!_rowsSet && _take is null)
        {
            return null;
        }

        BlockMask scope = new BlockMask(tree.Root.RowCount, natural);
        scope.KeepOnly(rows);
        if (_take is not null)
        {
            for (int block = 0; block < scope.BlockCount; block++)
            {
                if (scope.IsLive(block) && !_take.Touches(scope.BlockRange(block)))
                {
                    scope.Kill(block);
                }
            }
        }

        return scope;
    }

    /// <summary>
    /// What the scan's first step asks the filter's exact source, as <c>FilteredBatches</c> asks it:
    /// the rows it proves when they fit a batch, the structure that answered, and what asking cost.
    /// </summary>
    private async System.Threading.Tasks.ValueTask<(RowSelection? Proven, string? Structure, ScanCounters? Cost)> ProbeAsync(
        RowRange rows, long natural, SplitPlan plan, Compute.ZonePruningPlan.PruningPlan pruning,
        System.Threading.CancellationToken cancellationToken)
    {
        Compute.ZonePruner? zones = pruning.Zones;
        if (_orderPath is not null || !_compact || !_prune || _filter is null || _take is not null || pruning.Located
            || !Keys.ExactCover.MayExist(_file, _filter, _indexes)
            || !FilteredBatches.MayFitBatch(plan, natural, zones, pruning.Live))
        {
            return (null, null, null);
        }

        ScanCounters cost = new ScanCounters();
        Keys.ExactCover? cover = await Keys.ExactCover
            .TryCreateAsync(_file, _filter, _indexes, cancellationToken, zones, cost)
            .ConfigureAwait(false);
        if (cover is null)
        {
            return (null, null, null);
        }

        string structure = cover.Kind switch
        {
            KeySourceKind.SortedColumn => "sorted column",
            _ => "sorted runs",
        };
        long[]? proven;
        try
        {
            proven = await cover.RowsAsync(rows, natural, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await cover.DisposeAsync().ConfigureAwait(false);
        }

        return (proven is null ? null : RowSelection.Create(proven, _file.RowCount), structure, cost);
    }

    /// <summary>Whether an exact source covers the filter, and its count.</summary>
    /// <param name="zones">The zone maps the plan read already, handed on so that they are not read again.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    private async System.Threading.Tasks.ValueTask<(bool Exact, long Count)> ExactAsync(
        Compute.ZonePruner? zones, System.Threading.CancellationToken cancellationToken)
    {
        if ((_tiers & TerminalTiers.ExactCover) == 0 || !_prune || _filter is null)
        {
            return (false, 0);
        }

        Keys.ExactCover? cover = await Keys.ExactCover
            .TryCreateAsync(_file, _filter, _indexes, cancellationToken, zones)
            .ConfigureAwait(false);
        if (cover is null)
        {
            return (false, 0);
        }

        try
        {
            return (true, cover.Count);
        }
        finally
        {
            await cover.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The key source <c>InKeyOrder</c> would walk, and the range it would walk.</summary>
    /// <param name="keyZones">The key column's zone map, when the plan read it already; null to let the source read it.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    private async System.Threading.Tasks.ValueTask<OrderExplanation> OrderAsync(
        Compute.ZoneColumn? keyZones, System.Threading.CancellationToken cancellationToken)
    {
        Keys.KeySource? source;
        KeySourceKind kind;
        string named = _orderComposite is null ? _orderPath! : "(" + string.Join(", ", _orderComposite) + ")";
        if (_orderComposite is not null)
        {
            (source, _) = _indexes
                ? await Keys.SortedRunsSource.OpenCompositeAsync(_file, _orderComposite, cancellationToken).ConfigureAwait(false)
                : (null, null);
            kind = source is null ? KeySourceKind.None : KeySourceKind.SortedRuns;
        }
        else
        {
            (source, kind) = await Keys.KeyCursorBuilder
                .OpenSourceAsync(_file, _orderPath!, _indexes, cancellationToken, keyZones)
                .ConfigureAwait(false);
        }

        if (source is null)
        {
            return new OrderExplanation(named, KeySourceKind.None, 0, 0, null, 0, _descending);
        }

        try
        {
            // A composite walk is not narrowed by the filter (InKeyOrder(paths)).
            List<(long Low, long High)> slices = await Keys.ExactCover
                .RangeAsync(_orderComposite is null ? _filter : null, source, _orderPath!, cancellationToken)
                .ConfigureAwait(false);
            long entries = 0;
            foreach ((long low, long high) in slices)
            {
                entries += high - low;
            }

            int runsInRange = await source.RunsOverlappingAsync(slices, cancellationToken).ConfigureAwait(false);
            return new OrderExplanation(named, kind, source.Runs, runsInRange, source.EntryCount, entries, _descending);
        }
        finally
        {
            await source.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// How many rows the scan would return, exactly, without returning them.
    /// </summary>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>The count.</returns>
    /// <remarks>
    /// The count is pushed into the structures, split by split, cheapest proof first: a split the
    /// zone maps rule out counts nothing and reads nothing; one they decide whole counts from the
    /// bounds already in memory; the rest are decoded and the filter evaluated, with no batch
    /// built, no rows gathered, and one split of memory at a time. <see cref="Where"/>,
    /// <see cref="Rows"/>, <see cref="Take"/> and <see cref="WithPruning"/> are honoured exactly
    /// as <see cref="ExecuteAsync"/> honours them: a terminal is the scan with a different output,
    /// never a different scan. Without a filter it is arithmetic and reads nothing.
    /// </remarks>
    public System.Threading.Tasks.ValueTask<long> CountAsync(
        System.Threading.CancellationToken cancellationToken = default) =>
        Terminal().CountAsync(cancellationToken);

    /// <summary>
    /// <see cref="CountAsync"/> without <paramref name="rows"/>, whatever the filter says of them,
    /// taken out tier by tier in the same pass: arithmetic without a filter or on a sorted column's
    /// slices, a whole verdict of the zone maps on a split that holds some, a decode with them cleared.
    /// </summary>
    /// <exception cref="InvalidOperationException">The scan takes rows, which it would take by their own places.</exception>
    internal System.Threading.Tasks.ValueTask<long> CountExcludingAsync(
        IRowExclusion rows, System.Threading.CancellationToken cancellationToken) =>
        Terminal(excluded: rows ?? throw new ArgumentNullException(nameof(rows))).CountAsync(cancellationToken);

    /// <summary>
    /// Whether the scan would return at least one row.
    /// </summary>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>Whether some row matches.</returns>
    /// <remarks>
    /// <see cref="CountAsync"/> stopped at the first split that counts: an empty mask answers
    /// without a read, a split the zone maps prove answers from memory, and the bad case reads
    /// every live split once and materializes none. It is an exact membership probe, where
    /// <see cref="VortexFilePruningExtensions.MayMatch"/> answers with a superset.
    /// </remarks>
    public System.Threading.Tasks.ValueTask<bool> AnyAsync(
        System.Threading.CancellationToken cancellationToken = default) =>
        Terminal().AnyAsync(cancellationToken);

    /// <summary><see cref="AnyAsync"/> without <paramref name="rows"/>, as <see cref="CountExcludingAsync"/> leaves them out.</summary>
    /// <exception cref="InvalidOperationException">The scan takes rows.</exception>
    internal System.Threading.Tasks.ValueTask<bool> AnyExcludingAsync(
        IRowExclusion rows, System.Threading.CancellationToken cancellationToken) =>
        Terminal(excluded: rows ?? throw new ArgumentNullException(nameof(rows))).AnyAsync(cancellationToken);

    /// <summary>
    /// The smallest non-null value of <paramref name="path"/> among the rows the scan would
    /// return, in the filter's order; <see cref="FilterLiteral.Null"/> when there is none.
    /// </summary>
    /// <param name="path">The column, <c>.</c>-separated for a nested field.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>The minimum.</returns>
    /// <remarks>
    /// Cheapest resolution first: the file's own statistic when the scan is the whole file and
    /// the statistic is <c>Exact</c> (no read); the zone map's bounds for every split they decide
    /// whole, an <c>Inexact</c> bound being a candidate decoded only when it could still win;
    /// the decode of what is left, with a running extreme and one split of memory at a time. A
    /// NaN is never the minimum nor the maximum, as the statistics have it.
    /// <see cref="Where"/>, <see cref="Rows"/>, <see cref="Take"/> and <see cref="WithPruning"/>
    /// are honoured exactly as <see cref="ExecuteAsync"/> honours them.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="path"/> does not resolve against the file's schema.</exception>
    /// <exception cref="NotSupportedException">The column's type is not one the filter supports.</exception>
    public System.Threading.Tasks.ValueTask<FilterLiteral> MinAsync(
        string path, System.Threading.CancellationToken cancellationToken = default) =>
        Terminal(Resolved(path)).ExtremeAsync(path, wantMin: true, cancellationToken);

    /// <summary>
    /// The largest non-null value of <paramref name="path"/> among the rows the scan would
    /// return, in the filter's order; <see cref="FilterLiteral.Null"/> when there is none.
    /// </summary>
    /// <param name="path">The column, <c>.</c>-separated for a nested field.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>The maximum.</returns>
    /// <remarks>See <see cref="MinAsync"/>.</remarks>
    /// <exception cref="ArgumentException"><paramref name="path"/> does not resolve against the file's schema.</exception>
    /// <exception cref="NotSupportedException">The column's type is not one the filter supports.</exception>
    public System.Threading.Tasks.ValueTask<FilterLiteral> MaxAsync(
        string path, System.Threading.CancellationToken cancellationToken = default) =>
        Terminal(Resolved(path)).ExtremeAsync(path, wantMin: false, cancellationToken);

    /// <summary>
    /// Tallies the paths of those of <paramref name="question"/>'s variant columns the file's path directories answer for,
    /// among the rows the scan keeps but <paramref name="excluded"/>: a top-level column's directory, where the file holds one
    /// the question takes, for the groups of rows the scan keeps. A count's plan says which groups the scan keeps none of and
    /// which every row of, with no read; the rows of the others are read, the filter's columns alone, and the rows each keeps
    /// counted, which says the rest. The groups then kept in part are read again and their paths counted, of the rows kept and
    /// of the others, where they are few (<see cref="Types.Variants.GroupVerdicts.EdgesWorthCounting"/>): no path is then
    /// listed that no kept row holds; where they are many, a directory's values there are taken in the share of their rows
    /// kept. The columns left, whose kept rows the caller counts once for all of them; null for none.
    /// </summary>
    internal async System.Threading.Tasks.ValueTask<List<PathColumn>?> TallyDirectoriesAsync(
        PathsQuestion question, IRowExclusion? excluded, System.Threading.CancellationToken cancellationToken)
    {
        List<PathColumn>? left = null;
        List<(PathColumn Column, Indexes.VariantDirectory.DirectoryBody Body)> opened = [];
        try
        {
            foreach (PathColumn column in question.Columns)
            {
                int field = _take is null ? TopVariant(column.Field) : -1;
                if (field >= 0
                    && await Indexes.VariantDirectory.OpenAsync(_file, field, _metrics, cancellationToken).ConfigureAwait(false) is { } body)
                {
                    opened.Add((column, body));
                    continue;
                }

                (left ??= []).Add(column);
            }

            if (opened.Count == 0)
            {
                return left;
            }

            TerminalScan terminal = Terminal(excluded: excluded);
            KeptRows judge = await terminal.JudgeAsync(cancellationToken).ConfigureAwait(false);
            List<(PathColumn Column, Indexes.VariantDirectory.DirectoryBody Body)> taken = [];
            foreach ((PathColumn column, Indexes.VariantDirectory.DirectoryBody body) in opened)
            {
                column.Tally.Verdicts.Judge(body, judge);
                if (question.Exact && (column.Tally.Verdicts.Partial || column.Tally.Verdicts.PartGroups > 0))
                {
                    // Only exact rows asked for, which a directory says of groups kept whole alone: the kept rows counted.
                    (left ??= []).Add(column);
                    continue;
                }

                taken.Add((column, body));
            }

            // The directories that judged their groups alike settled together: their groups' rows read once.
            bool[] done = new bool[taken.Count];
            for (int i = 0; i < taken.Count; i++)
            {
                if (done[i])
                {
                    continue;
                }

                Types.Variants.GroupVerdicts verdicts = taken[i].Column.Tally.Verdicts;
                List<int> alike = [i];
                for (int j = i + 1; j < taken.Count; j++)
                {
                    if (!done[j] && taken[j].Column.Tally.Verdicts.SameAs(verdicts))
                    {
                        alike.Add(j);
                    }
                }

                Types.Variants.EdgeCounts[]? edges = null;
                if (verdicts.PartGroups > 0 && verdicts.Grouped && verdicts.Rows == _file.RowCount)
                {
                    long[] kept = await KeptByGroupAsync(terminal, verdicts, judge, cancellationToken).ConfigureAwait(false);
                    foreach (int a in alike)
                    {
                        taken[a].Column.Tally.Verdicts.Refine(kept, judge.Range);
                    }

                    if (verdicts.EdgesWorthCounting)
                    {
                        question.Reads.EdgeGranules += verdicts.PartGroups;
                        // The keys the directories place in the groups kept in part: the others, no row of those groups holds.
                        Types.Variants.ApartKeys keys = new Types.Variants.ApartKeys();
                        foreach (int a in alike)
                        {
                            keys.AddEdges(taken[a].Body, taken[a].Column.Tally.Verdicts);
                        }

                        edges = await CountEdgesAsync(verdicts, alike.ConvertAll(a => taken[a].Column.Field), keys, judge, question, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                else if (verdicts.PartGroups > 0)
                {
                    // A directory of no groups, or of rows not the file's: its values in the share of the rows a count keeps.
                    judge = await terminal.CountedAsync(judge, cancellationToken).ConfigureAwait(false);
                    foreach (int a in alike)
                    {
                        Types.Variants.GroupVerdicts other = taken[a].Column.Tally.Verdicts;
                        other.Share = judge.Share(other.WholeRows, other.PartRows);
                    }
                }

                for (int a = 0; a < alike.Count; a++)
                {
                    done[alike[a]] = true;
                    taken[alike[a]].Column.Tally.AddDirectory(taken[alike[a]].Body, edges?[a], exact: false);
                    question.Reads.Directories++;
                }
            }
        }
        finally
        {
            foreach ((_, Indexes.VariantDirectory.DirectoryBody body) in opened)
            {
                body.Dispose();
            }
        }

        return left;
    }

    /// <summary>
    /// The rows the scan keeps of each group <paramref name="verdicts"/> judged kept in part, by <paramref name="judge"/>: with
    /// no filter, the group's rows among the scan's but those left out; under one, the rows a count of those groups keeps
    /// (<see cref="TerminalScan.KeptByGroupAsync"/>), a count's work over them, the filter's columns alone read.
    /// </summary>
    private static async System.Threading.Tasks.ValueTask<long[]> KeptByGroupAsync(
        TerminalScan terminal, Types.Variants.GroupVerdicts verdicts, KeptRows judge, System.Threading.CancellationToken cancellationToken)
    {
        long[] kept = new long[verdicts.Groups];
        if (!judge.Filtered)
        {
            for (int g = 0; g < verdicts.Groups; g++)
            {
                if (verdicts.IsPart(g))
                {
                    RowRange held = new RowRange(g * verdicts.GroupRows, Math.Min((g + 1) * verdicts.GroupRows, verdicts.Rows)).Intersect(judge.Range);
                    kept[g] = held.Length - (judge.Excluded is { } left ? left.ExcludedBefore(held.End) - left.ExcludedBefore(held.Start) : 0);
                }
            }

            return kept;
        }

        await terminal.KeptByGroupAsync(judge, verdicts.GroupRows, verdicts.IsPart, kept, cancellationToken).ConfigureAwait(false);
        return kept;
    }

    /// <summary>
    /// The paths of <paramref name="columns"/> among the rows of the groups <paramref name="verdicts"/> judged kept in part, of
    /// those the scan keeps by <paramref name="judge"/> and of the others; the counts held under the question's memory.
    /// </summary>
    private async System.Threading.Tasks.ValueTask<Types.Variants.EdgeCounts[]> CountEdgesAsync(
        Types.Variants.GroupVerdicts verdicts, List<FieldExpr> columns, Types.Variants.ApartKeys keys, KeptRows judge, PathsQuestion question,
        System.Threading.CancellationToken cancellationToken)
    {
        Types.Variants.PathCensus[] kept = new Types.Variants.PathCensus[columns.Count];
        Types.Variants.PathCensus[] others = new Types.Variants.PathCensus[columns.Count];
        Types.Variants.EdgeCounts[] counts = new Types.Variants.EdgeCounts[columns.Count];
        for (int c = 0; c < columns.Count; c++)
        {
            kept[c] = new Types.Variants.PathCensus();
            others[c] = new Types.Variants.PathCensus();
            counts[c] = new Types.Variants.EdgeCounts();
        }

        using CensusMemory memory = new CensusMemory(question.Memory);
        try
        {
            await foreach (PartRows part in PartRowsAsync(verdicts, judge, columns, keys, question.Memory, cancellationToken).ConfigureAwait(false))
            {
                RecordBatch batch = part.Batch;
                long heldKeys = 0;
                question.Reads.EdgeRows += batch.RowCount;
                for (int c = 0; c < columns.Count; c++)
                {
                    // A shredded column as its shredding holds it, counted so; a column of values whole counted row by row.
                    int node = FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, columns[c], batch.RowCount);
                    if (Types.Variants.ApartCensus.IsGroup(batch.Arena, node))
                    {
                        Types.Variants.ApartCensus.Add(batch.Arena, node, batch.RowCount, part.Keep.AsSpan(0, part.Words), part.Other.AsSpan(0, part.Words), counts[c]);
                    }
                    else
                    {
                        Types.Variants.PathCensus.Counting counting = Types.Variants.PathCensus.Prepare(batch.Arena, node, batch.RowCount);
                        kept[c].Add(counting, part.Keep.AsSpan(0, part.Words));
                        others[c].Add(counting, part.Other.AsSpan(0, part.Words));
                    }

                    heldKeys += kept[c].HeldKeys + others[c].HeldKeys + counts[c].Count;
                }

                if (!await memory.TryHoldAsync(heldKeys, cancellationToken).ConfigureAwait(false))
                {
                    // Each path counted once for the rows kept and the others, which a directory's entries are set against whole.
                    Sum();
                    long summed = 0;
                    foreach (Types.Variants.EdgeCounts counted in counts)
                    {
                        summed += counted.Count;
                    }

                    memory.Hold(summed);
                }
            }

            Sum();
            return counts;
        }
        finally
        {
            for (int c = 0; c < columns.Count; c++)
            {
                kept[c].Release();
                others[c].Release();
            }
        }

        // What the censuses counted goes to the counts of their columns, and they start again from nothing.
        void Sum()
        {
            for (int c = 0; c < counts.Length; c++)
            {
                counts[c].Add(kept[c], others[c]);
                kept[c].Release();
                others[c].Release();
                (kept[c], others[c]) = (new Types.Variants.PathCensus(), new Types.Variants.PathCensus());
            }
        }
    }

    /// <summary>Whether the filter's path <paramref name="path"/> lies in a column of the file that holds a variant, at any depth.</summary>
    private bool ReadsVariant(FieldExpr path)
    {
        int field = _file.DType.IndexOfField(path.SegmentsUtf8[0]);
        return field < 0 || HoldsVariantBelow(_file.DType.GetField(field), depth: 1);
    }

    /// <summary>Whether <paramref name="type"/> is a variant or holds one, a struct's field or a list's element.</summary>
    private static bool HoldsVariantBelow(DType type, int depth)
    {
        VortexLimits.CheckDepth(depth, VortexLimits.MaxDTypeDepth, "Variant search");
        switch (type.Kind)
        {
            case DTypeKind.Variant:
                return true;
            case DTypeKind.Struct:
                for (int f = 0; f < type.FieldCount; f++)
                {
                    if (HoldsVariantBelow(type.GetField(f), depth + 1))
                    {
                        return true;
                    }
                }

                return false;
            case DTypeKind.List or DTypeKind.FixedSizeList:
                return HoldsVariantBelow(type.ElementType, depth + 1);
            default:
                return false;
        }
    }

    /// <summary>A batch of the rows of groups kept in part, with a bit a row the scan keeps and one a row it leaves of those groups, valid until the next.</summary>
    private sealed class PartRows
    {
        internal RecordBatch Batch = null!;
        internal ulong[] Keep = [];
        internal ulong[] Other = [];
        internal int Words;
    }

    /// <summary>
    /// The rows of the groups <paramref name="verdicts"/> judged kept in part, those groups read alone with <paramref name="columns"/>
    /// and the filter's, each batch's rows told kept or left: kept when the filter keeps them, inside the scan's rows, and
    /// not left out by <paramref name="judge"/>; a row of a group not kept in part, which a split wider than a group brings,
    /// neither. A shredded variant column is read as its shredding holds it, of its keys those <paramref name="keys"/> names
    /// alone, when the filter reads no variant column, which it evaluates put back. The groups are the live blocks of one scan,
    /// which reads each chunk once and, over a store whose read is a round trip, reads ahead under <paramref name="memory"/>:
    /// a scan a run of groups asked for a chunk eight runs lie in eight times, one round trip after the other.
    /// </summary>
    private async IAsyncEnumerable<PartRows> PartRowsAsync(
        Types.Variants.GroupVerdicts verdicts, KeptRows judge, List<FieldExpr> columns, Types.Variants.ApartKeys keys, QueryMemory? memory,
        [System.Runtime.CompilerServices.EnumeratorCancellation] System.Threading.CancellationToken cancellationToken)
    {
        bool apart = columns.Count > 0 && (_filterPaths ?? []).TrueForAll(path => !ReadsVariant(path));
        FilterEvaluator? evaluator = _filter is null ? null : new FilterEvaluator(_filter);
        RowRange range = judge.Range;
        IRowExclusion? excluded = judge.Excluded;
        byte[] states = [];
        PartRows rows = new PartRows();

        BlockMask groups = new BlockMask(verdicts.Rows, verdicts.GroupRows);
        int first = verdicts.Groups;
        int last = 0;
        for (int g = 0; g < verdicts.Groups; g++)
        {
            if (verdicts.IsPart(g))
            {
                first = Math.Min(first, g);
                last = g;
            }
            else
            {
                groups.Kill(g);
            }
        }

        if (first > last)
        {
            yield break;
        }

        ScanBuilder read = new ScanBuilder(_file)
            .Rows(new RowRange(first * verdicts.GroupRows, Math.Min((last + 1) * verdicts.GroupRows, verdicts.Rows)))
            .WithGranules(_granules).WithPruned(groups).WithMaxBatchRows((int)Math.Min(verdicts.GroupRows, int.MaxValue));
        read._metrics = _metrics;
        read._indexes = _indexes;
        FieldMaskBuilder fields = read.Fields();
        foreach (FieldExpr column in columns)
        {
            ScanProjection.IncludeField(_file.DType, column, fields, nameof(columns));
        }

        foreach (FieldExpr path in _filterPaths ?? [])
        {
            ScanProjection.IncludeField(_file.DType, path, fields, nameof(columns));
        }

        using QueryMemory.Reservation ahead = read.ReserveReadsAhead(memory);
        await foreach (RecordBatch batch in (apart ? read.ApartAsync(keys, ApartVariants.Presence) : read.ExecuteAsync()).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            int count = batch.RowCount;
            int words = (count + 63) >> 6;
            if (count == 0)
            {
                continue;
            }

            if (rows.Keep.Length < words)
            {
                rows.Keep = new ulong[words];
                rows.Other = new ulong[words];
            }

            Span<ulong> keep = rows.Keep.AsSpan(0, words);
            keep.Clear();
            if (evaluator is not null)
            {
                if (states.Length < count)
                {
                    states = new byte[count];
                }

                evaluator.Evaluate(batch.Arena, batch.RootIndex, count, states.AsSpan(0, count));
                Trilean.ToWords(states.AsSpan(0, count), Trilean.True, equal: true, keep);
            }
            else
            {
                keep.Fill(ulong.MaxValue);
            }

            // The rows outside the scan's, and those left out, are not kept.
            long start = batch.StartRow;
            long end = start + count;
            Clear(keep, start, start, Math.Min(end, range.Start));
            Clear(keep, start, Math.Max(start, range.End), end);
            if (excluded is not null)
            {
                for (int run = excluded.FirstEndingAfter(start); run < excluded.Runs && excluded.StartOf(run) < end; run++)
                {
                    Clear(keep, start, Math.Max(start, excluded.StartOf(run)), Math.Min(end, excluded.EndOf(run)));
                }
            }

            Span<ulong> other = rows.Other.AsSpan(0, words);
            for (int w = 0; w < words; w++)
            {
                other[w] = ~keep[w];
            }

            if ((count & 63) != 0)
            {
                keep[^1] &= (1UL << (count & 63)) - 1;
                other[^1] &= (1UL << (count & 63)) - 1;
            }

            for (long g = start / verdicts.GroupRows; g * verdicts.GroupRows < end; g++)
            {
                if (!verdicts.IsPart((int)g))
                {
                    long from = Math.Max(start, g * verdicts.GroupRows);
                    long to = Math.Min(end, (g + 1) * verdicts.GroupRows);
                    Clear(keep, start, from, to);
                    Clear(other, start, from, to);
                }
            }

            rows.Batch = batch;
            rows.Words = words;
            yield return rows;
        }

        static void Clear(Span<ulong> words, long first, long from, long to) => ClearRows(words, first, from, to);
    }

    /// <summary>
    /// Clears the bits of rows [<paramref name="from"/>, <paramref name="to"/>) of a batch whose first row is
    /// <paramref name="first"/>, a word at a time: the two edge words masked, the words between cleared whole, where a bit at
    /// a time walked a group of rows left out bit by bit.
    /// </summary>
    internal static void ClearRows(Span<ulong> words, long first, long from, long to)
    {
        if (to <= from)
        {
            return;
        }

        int start = (int)(from - first);
        int last = (int)(to - first - 1);
        int startWord = start >> 6;
        int lastWord = last >> 6;
        ulong head = ulong.MaxValue << (start & 63);
        ulong tail = ulong.MaxValue >> (63 - (last & 63));
        if (startWord == lastWord)
        {
            words[startWord] &= ~(head & tail);
            return;
        }

        words[startWord] &= ~head;
        words[(startWord + 1)..lastWord].Clear();
        words[lastWord] &= ~tail;
    }

    /// <summary>The top-level field of the file that <paramref name="column"/> names, when it is a variant column; -1 otherwise.</summary>
    private int TopVariant(Expressions.FieldExpr column)
    {
        if (column.SegmentsUtf8.Length != 1)
        {
            return -1;
        }

        int field = _file.DType.IndexOfField(column.SegmentsUtf8[0]);
        return field >= 0 && _file.DType.GetField(field).Kind == DTypeKind.Variant ? field : -1;
    }

    /// <summary>Forces terminal tiers off, for the tests that hold every tier to the decode.</summary>
    /// <param name="tiers">The tiers a terminal may take; <see cref="TerminalTiers.Decode"/> is always taken.</param>
    /// <returns>This builder.</returns>
    internal ScanBuilder WithTiers(TerminalTiers tiers)
    {
        _tiers = tiers;
        return this;
    }

    /// <summary>A path checked against the schema now, so a typo is an error with the schema in hand.</summary>
    private string Resolved(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        ScanProjection.IncludePath(_file.DType, path, new FieldMaskBuilder(), nameof(path));
        return path;
    }

    /// <summary>
    /// The rows the scan covers and the batch size it runs at -- the same frame for the scan,
    /// its plan and its terminals.
    /// </summary>
    /// <param name="tree">The parsed layout tree.</param>
    /// <returns>The row range, the file's natural batch size, and the cap the scan runs at.</returns>
    /// <remarks>
    /// <para>
    /// A take narrows the planned range to the span its indices cover, which already skips every
    /// split outside it; the ones inside it that hold no wanted row are skipped per split.
    /// </para>
    /// <para>
    /// A scan that only reads is batched by the window, as many zones as a window holds: the fixed
    /// cost of a batch is paid once a window, and a window of one batch is decoded straight into it
    /// rather than held decoded for the batches after it. A filter, a take and an order work zone
    /// by zone -- a zone is what is pruned, proven and kept -- and a batch of several zones would
    /// read the ones they drop, so those scans are batched by the zone; a filtered scan in file
    /// order then reads a run of zones its zone maps prove whole as one batch, up to the window,
    /// since nothing in them is dropped.
    /// </para>
    /// </remarks>
    private (RowRange Rows, long Natural, long Cap) Frame(LayoutTree tree)
    {
        RowRange whole = new RowRange(0, tree.Root.RowCount);
        RowRange rows = _rowsSet ? _rows.Intersect(whole) : whole;
        if (_take is not null)
        {
            rows = _take.Bounds.Intersect(whole);
        }

        long natural = SplitPlan.NaturalBatchRows(tree);
        if (natural > int.MaxValue)
        {
            natural = int.MaxValue;
        }

        // A caller's mask of blocks with no filter is read a block a split: wider, a split would run into a block it leaves out.
        long batch = _filter is null && _take is null && _orderPath is null && _granted is null ? WindowBatch(natural) : natural;

        return (rows, natural, Capped(batch));
    }

    /// <summary>As many of the file's zones as a window holds, and at least one.</summary>
    private long WindowBatch(long natural) => Math.Max(1, _windowRows / natural) * natural;

    /// <summary><paramref name="batch"/> under the caller's cap, which only ever lowers it.</summary>
    private long Capped(long batch) => _maxBatchRows > 0 && _maxBatchRows < batch ? _maxBatchRows : batch;

    /// <summary>
    /// The terminal form of this scan: it reads the filter's columns, and the one an extreme is
    /// asked of, and nothing else, since it has no batch to fill.
    /// </summary>
    /// <param name="extraPath">The column a <c>Min</c> or <c>Max</c> reads, or null for a count.</param>
    /// <param name="excluded">The rows a count or an any leaves out, or null for none.</param>
    private TerminalScan Terminal(string? extraPath = null, IRowExclusion? excluded = null)
    {
        LayoutTree tree = _file.LayoutTree;
        ScanProjection read = _filter is null && extraPath is null
            ? ScanProjection.All
            : Only(_filterPaths, extraPath);
        (RowRange rows, _, long cap) = Frame(tree);
        bool wholeFile = !_rowsSet && _take is null;
        if (excluded is not null && _take is not null)
        {
            throw new InvalidOperationException(
                "Rows left out serve a count of the file's rows, never of rows taken by their places: the caller maps a take past them.");
        }

        // A count reads the filter's variant columns through their keys, as a scan does; an extreme reads its own column whole.
        IReadOnlyDictionary<string, string[]>? keys = extraPath is null && _filter is not null
            ? _variantKeys ?? Indexes.VariantKeyReads.Of([], _filter)
            : null;
        return new TerminalScan(
            _file, tree, _filter, rows, wholeFile, cap, read, _take, _prune, _tiers, _metrics, _indexes, excluded, keys, _granules, _degree)
        {
            // Under its session's budget, as a scan counts: a session that sets its own held its terminals to the process's.
            Account = _account ?? QueryMemoryBudget.Of(_file.Session).Account,
        };
    }

    /// <summary>The projection of exactly the fields a filter reads, plus one.</summary>
    private ScanProjection Only(List<FieldExpr>? filterPaths, string? extraPath)
    {
        FieldMaskBuilder builder = new FieldMaskBuilder();
        if (filterPaths is not null)
        {
            for (int i = 0; i < filterPaths.Count; i++)
            {
                ScanProjection.IncludeField(_file.DType, filterPaths[i], builder, "filter");
            }
        }

        if (extraPath is not null)
        {
            ScanProjection.IncludePath(_file.DType, extraPath, builder, nameof(extraPath));
        }

        return ScanProjection.Create(builder.Build());
    }

    /// <summary>Whether the key column, or a struct above it, is nullable: whether rows can have no key.</summary>
    private bool MayBeNull(string path)
    {
        DType current = _file.DType;
        foreach (string segment in path.Split('.'))
        {
            int field = current.IndexOfField(System.Text.Encoding.UTF8.GetBytes(segment));
            if (field < 0)
            {
                // A field whose name holds a dot: the projection resolved it, the walk here cannot,
                // and assuming it nullable costs one pruned scan at most.
                return true;
            }

            current = current.GetField(field);
            if (current.IsNullable)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The rows a key-ordered scan delivers after its walk: those whose key is null, which no source
    /// holds, in file order -- reversed, split by split, when the scan is descending.
    /// </summary>
    /// <remarks>
    /// A filtered scan under <c>IsNull(key)</c> conjoined with the caller's own filter, so the zone
    /// maps' null counts prune every block that holds no null key before a byte of it is read. A
    /// split is at most one batch, so the descending tail reverses one batch at a time and memory
    /// stays one batch.
    /// </remarks>
    private IAsyncEnumerable<RecordBatch> NullKeysAsync(LayoutTree tree, RowRange rows, ScanProjection keep, long cap)
    {
        VortexExpr isNull = Expr.IsNull(Expr.Field(_orderPath!));
        VortexExpr filter = _filter is null ? isNull : Expr.And(isNull, _filter);
        ScanProjection read = Union(keep, [.. _filterPaths ?? [], Expr.Field(_orderPath!)]);
        SplitPlan plan = SplitPlan.Compute(tree, rows, read.RootMask, cap, _windowRows);
        return _descending
            ? ReversedAsync(ScanAsync(reverse: true))
            : ScanAsync(reverse: false);

        FilteredBatches ScanAsync(bool reverse) => new FilteredBatches(
            new BatchAsyncEnumerable(_file, tree, read, keep, plan, _degree, filter, null, _metrics, reverse) { Account = _account },
            filter, _prune, _indexes, rows);
    }

    /// <summary>
    /// The rows of <paramref name="rows"/> a key-ordered scan reads of a column whose rows lie in its order, those of the
    /// blocks <paramref name="live"/> holds: a scan of them in file order, or from the last when the order descends, that
    /// goes on from what the walk before it left <paramref name="held"/>.
    /// </summary>
    private IAsyncEnumerable<RecordBatch> InRowOrderAsync(LayoutTree tree, RowRange rows, ScanProjection read, ScanProjection keep, BlockMask? live, ScanSegments held)
    {
        long natural = Math.Min(SplitPlan.NaturalBatchRows(tree), int.MaxValue);
        SplitPlan plan = SplitPlan.Compute(tree, rows, read.RootMask, Capped(_filter is null ? WindowBatch(natural) : natural), _windowRows);
        BatchAsyncEnumerable batches = new BatchAsyncEnumerable(_file, tree, read, keep, plan, _degree, _filter, null, _metrics, _descending)
        {
            Account = _account,
            Prefetch = _prefetch,
            ConsumerHoldsLane = _consumerLane,
            GoesOnFrom = held,
        };

        // Pruned already, and its exact ranges are these rows.
        FilteredBatches scan = new FilteredBatches(batches, _filter, prune: false, _indexes, rows) { Refined = true, Live = live };
        return _descending ? ReversedAsync(scan) : scan;
    }

    /// <summary>The batches of <paramref name="scan"/>, a scan's from its last split on, each one's rows reversed.</summary>
    private static async IAsyncEnumerable<RecordBatch> ReversedAsync(FilteredBatches scan)
    {
        // The permutation of a batch of n rows is n-1 … 0 and depends on nothing else, so it is
        // shared by every batch of the same length. Kept across the walk and refilled only when the
        // length changes, it costs one array per scan instead of one per batch.
        int[] order = [];
        int ordered = 0;

        // The reversed rows are a view the walk binds again per batch, as the scan binds its own.
        RecordBatch? reversed = null;
        try
        {
            await foreach (RecordBatch batch in scan.ConfigureAwait(false))
            {
                if (batch.RowCount > order.Length)
                {
                    order = new int[batch.RowCount];
                    ordered = 0;
                }

                if (ordered != batch.RowCount)
                {
                    for (int row = 0; row < batch.RowCount; row++)
                    {
                        order[row] = batch.RowCount - 1 - row;
                    }

                    ordered = batch.RowCount;
                }

                // In the batch's own arena: the scan owns it, and resets it at its next batch.
                int root = CanonicalFilter.Apply(batch.Arena, batch.RootIndex, order.AsSpan(0, batch.RowCount));
                reversed?.Dispose();
                reversed = RecordBatch.Over(batch.Arena, root, batch.StartRow, reversed);
                yield return reversed;
            }
        }
        finally
        {
            reversed?.Dispose();
        }
    }

    /// <summary>The projection widened by every field a filter reads.</summary>
    private ScanProjection Union(ScanProjection keep, List<FieldExpr> filterPaths)
    {
        FieldMaskBuilder builder = new FieldMaskBuilder();
        builder.Include(keep.RootMask);
        for (int i = 0; i < filterPaths.Count; i++)
        {
            ScanProjection.IncludeField(_file.DType, filterPaths[i], builder, "filter");
        }

        return ScanProjection.Create(builder.Build());
    }

    /// <summary>Every column a filter reads, in the order it names them.</summary>
    internal static void FieldsOf(VortexExpr filter, List<FieldExpr> into)
    {
        Collector collector = new Collector(into);
        VisitFields(filter, ref collector);
    }

    /// <summary>What a walk over the columns a filter reads does with each one.</summary>
    internal interface IFieldVisitor
    {
        /// <summary>Takes one column.</summary>
        /// <param name="field">The column, as the filter names it.</param>
        /// <returns>Whether the walk goes on.</returns>
        bool Visit(FieldExpr field);
    }

    /// <summary>Hands every column a filter reads to <paramref name="visitor"/>, in the order it names them.</summary>
    /// <param name="filter">The filter.</param>
    /// <param name="visitor">What takes each column.</param>
    /// <returns>Whether the walk went to its end.</returns>
    internal static bool VisitFields<TVisitor>(VortexExpr filter, ref TVisitor visitor)
        where TVisitor : IFieldVisitor, allows ref struct
    {
        switch (filter)
        {
            case FieldExpr field:
                return visitor.Visit(field);
            case ComparisonExpr comparison:
                return visitor.Visit(comparison.Field);
            case ColumnComparisonExpr columns:
                return visitor.Visit(columns.Left) && visitor.Visit(columns.Right);
            case NullCheckExpr check:
                return visitor.Visit(check.Field);
            case InExpr membership:
                return visitor.Visit(membership.Field);
            case TupleInExpr tuples:
                foreach (FieldExpr field in tuples.Fields)
                {
                    if (!visitor.Visit(field))
                    {
                        return false;
                    }
                }

                return true;
            case StringMatchExpr match:
                return visitor.Visit(match.Field);
            case ListContainsExpr contains:
                return visitor.Visit(contains.Field);
            case NotExpr negation:
                return VisitFields(negation.Operand, ref visitor);
            case LogicalExpr logical:
                return VisitFields(logical.Left, ref visitor) && VisitFields(logical.Right, ref visitor);
            case Compute.VariantFilterExpr fence:
                return VisitFields(fence.Inner, ref visitor);
            default:
                return true;
        }
    }

    /// <summary>Lists the columns in the order the filter names them.</summary>
    private readonly struct Collector(List<FieldExpr> into) : IFieldVisitor
    {
        public bool Visit(FieldExpr field)
        {
            into.Add(field);
            return true;
        }
    }

    /// <summary>Adds <paramref name="mask"/> to the projection: the columns a record reads, resolved by index.</summary>
    internal ScanBuilder ProjectMask(in FieldMask mask)
    {
        Fields().Include(in mask);
        return this;
    }

    private FieldMaskBuilder Fields() => _fields ??= new FieldMaskBuilder();
}

/// <summary>The scan entry point.</summary>
internal static class VortexFileScanExtensions
{
    /// <summary>Starts building a scan over <paramref name="file"/>.</summary>
    /// <param name="file">An open file.</param>
    /// <returns>A fresh builder.</returns>
    /// <remarks>
    /// An extension rather than a method on <see cref="VortexFile"/> so that file-open does not
    /// depend on scan.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="file"/> is null.</exception>
    public static ScanBuilder ScanBuilder(this VortexFile file) => new ScanBuilder(file);
}
