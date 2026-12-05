using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Indexes;
using Vorticity.Writing;

namespace Vorticity;

/// <summary>How much the writer does beyond the data.</summary>
internal enum WriteProfile
{
    /// <summary>Everything the options ask for.</summary>
    Default = 0,

    /// <summary>
    /// No index, whatever <see cref="VortexWriteOptions.WritePolicy"/> says: byte for byte a write under
    /// <see cref="WritePolicy.None"/> with the same <see cref="VortexWriteOptions.Identity"/>.
    /// </summary>
    Fastest = 1,
}

/// <summary>What one written file looks like: its blocks, encodings, edition, statistics, indexes and metadata.</summary>
public sealed record VortexWriteOptions
{
    private readonly int _blockRows = 8_192;
    private readonly int _chunkTargetBytes;
    private readonly int _stringBoundBytes = 16;
    private readonly int _degreeOfParallelism;
    private readonly int _zstdLevel;
    private readonly IndexPolicy _indexes = IndexPolicy.None;
    private readonly ImmutableDictionary<string, EncodingHint> _hints = ImmutableDictionary<string, EncodingHint>.Empty.WithComparers(StringComparer.Ordinal);
    private readonly ImmutableDictionary<string, int> _columnChunkTargets = ImmutableDictionary<string, int>.Empty.WithComparers(StringComparer.Ordinal);
    private readonly ImmutableDictionary<string, int> _zstdLevels = ImmutableDictionary<string, int>.Empty.WithComparers(StringComparer.Ordinal);
    private readonly ImmutableDictionary<string, ReadOnlyMemory<byte>> _metadata = ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty.WithComparers(StringComparer.Ordinal);
    private bool _oneChunkPerWrite;
    private bool _noByteTarget;
    private WritePolicy? _writePolicy;
    private int? _budgetPerMille;
    private IKeyEncoder? _keyEncoder;
    private WriteProfile? _profile;

    /// <summary>The defaults.</summary>
    internal static VortexWriteOptions Default { get; } = new VortexWriteOptions();

    /// <summary>Rows per block: the unit of pruning, of a take, and of a filtered scan's batch.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public int BlockRows
    {
        get => _blockRows;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _blockRows = value;
        }
    }

    /// <summary>
    /// The bytes gathered before a chunk of whole blocks is sealed at a flush; 0, the default, lets
    /// the writer size its chunks by what they hold.
    /// </summary>
    /// <remarks>
    /// Sized by the writer, a chunk holds as many whole blocks as keep its widest column within a
    /// megabyte of values, between one block and 128, and its rows within 64 MiB. A chunk of a column
    /// is what a read fetches of it, so a selective read fetches little more than it wants, and at
    /// eight bytes a value that is sixteen blocks, which amortizes what a reader pays per chunk.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int ChunkTargetBytes
    {
        get => _chunkTargetBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _chunkTargetBytes = value;
        }
    }

    /// <summary>
    /// The bytes a column's chunks gather, by top-level column name, for a column that wants larger
    /// chunks than the file's: a dictionary, say, paid once for more rows. Its chunks span whole
    /// chunks of the file, and the other columns keep theirs, which is what a read of them fetches.
    /// </summary>
    /// <remarks>
    /// A target no larger than what the column holds in one of the file's chunks changes nothing.
    /// The column's rows wait, as canonical values, until they reach its target, and a flush or the
    /// completion writes what waits. A file whose columns are chunked apart cannot be appended to.
    /// A name that is no top-level column, or a target that is not positive, throws at
    /// <c>CreateWriter</c>.
    /// </remarks>
    public ImmutableDictionary<string, int> ColumnChunkTargetBytes
    {
        get => _columnChunkTargets;
        init => _columnChunkTargets = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>What the writer optimises for; <see cref="CompressionProfile.None"/> writes every column canonically.</summary>
    public CompressionProfile Compression { get; init; } = CompressionProfile.Auto;

    /// <summary>
    /// The zstd level of the columns zstd takes, which their trials are priced at too; 0, the
    /// default, is zstd's own default, 3. Level 1 or a negative one writes faster and larger, a
    /// higher one, up to 22, smaller and slower, and its frames decode a little faster.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The level is below <see cref="ManagedCompressions.Zstd.ZstdCompressor.MinLevel"/> or above
    /// <see cref="ManagedCompressions.Zstd.ZstdCompressor.MaxLevel"/>.
    /// </exception>
    public int ZstdLevel
    {
        get => _zstdLevel;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, ManagedCompressions.Zstd.ZstdCompressor.MinLevel);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, ManagedCompressions.Zstd.ZstdCompressor.MaxLevel);
            _zstdLevel = value;
        }
    }

    /// <summary>
    /// The zstd level of a column's zstd frames, by top-level column name, for a column whose values a level other than
    /// <see cref="ZstdLevel"/> serves better: random identifiers, whose matches of five bytes cost more than they save,
    /// take level 1 smaller and faster than 3. The level holds for every zstd frame of the column's chunks, those of the
    /// children its encodings make included, and their trials are priced at it; 0 is <see cref="ZstdLevel"/>.
    /// </summary>
    /// <remarks>
    /// A name that is no top-level column, or a level out of zstd's range, throws at <c>CreateWriter</c>.
    /// </remarks>
    public ImmutableDictionary<string, int> ZstdLevels
    {
        get => _zstdLevels;
        init => _zstdLevels = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// How many threads the writer summarizes its columns on as the rows come in, compresses a
    /// chunk's columns on side by side, and a column's zstd frames on; 0 for the session's
    /// <see cref="VortexSessionOptions.MaxDegreeOfParallelism"/>. The file is the same bytes
    /// whatever the degree.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int DegreeOfParallelism
    {
        get => _degreeOfParallelism;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _degreeOfParallelism = value;
        }
    }

    /// <summary>
    /// The encoding to write a column with, by column path, for a caller who knows. A hint is priced
    /// against each chunk and written when it still applies, under every profile. Only a constant
    /// and an arithmetic progression, which cost nothing per row, are written before it. An unknown
    /// path throws at <c>CreateWriter</c>.
    /// </summary>
    public ImmutableDictionary<string, EncodingHint> Hints
    {
        get => _hints;
        init => _hints = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// The edition every component of the file must belong to: which readers must be able to open it.
    /// The default is the edition the most deployed Rust reader accepts, not the newest.
    /// </summary>
    public VortexEdition TargetEdition { get; init; } = VortexEditions.Default;

    /// <summary>Whether the file carries its statistics: per column the null count and the order, and the exact minimum and maximum of a numeric column.</summary>
    public bool WriteStatistics { get; init; } = true;

    /// <summary>
    /// Whether a file this library opens, created or appended to, is on the device when
    /// <c>CompleteAsync</c> returns; false by default.
    /// </summary>
    /// <remarks>
    /// Everything the postscript names reaches the device before the postscript is written, then
    /// the rest, so that a power cut never leaves a postscript over bytes that are not there: an
    /// append cut short is then a torn tail, which an open steps back from. A created file is then
    /// renamed over its path, and after a power cut the path holds either it, whole, or what was
    /// there before. The rename itself is not flushed: .NET has no managed call that flushes a
    /// directory, so a power cut right after <c>CompleteAsync</c> may leave the path holding what was
    /// there before, until the file system writes its directory; a caller that must know flushes it
    /// itself. A sink the caller brings is the caller's to make durable. Each completion costs two
    /// flushes to the device.
    /// </remarks>
    public bool Durable { get; init; }

    /// <summary>The byte limit of the bounds a text or binary column's zones carry, so that text filters prune; 0 for none.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int StringBoundBytes
    {
        get => _stringBoundBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _stringBoundBytes = value;
        }
    }

    /// <summary>The indexes to build; <see cref="IndexPolicy.None"/> by default.</summary>
    public IndexPolicy Indexes
    {
        get => _indexes;
        init => _indexes = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>The identity the file carries, pinned for a reproducible write: the same input gives the same bytes. Null draws a fresh one.</summary>
    public Guid? Identity { get; init; }

    /// <summary>User metadata the file carries, by key; read back through <c>VortexFile.Metadata</c>.</summary>
    /// <remarks>
    /// At most 14 entries, keys of at most 64 UTF-8 bytes, and none of the keys this library writes
    /// itself; <c>CreateWriter</c> refuses the rest. An append keeps the file's own entries, and an
    /// entry named again takes its new value.
    /// </remarks>
    public ImmutableDictionary<string, ReadOnlyMemory<byte>> Metadata
    {
        get => _metadata;
        init => _metadata = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>The index policy the engine writes under: the internal override when set, <see cref="Indexes"/> otherwise.</summary>
    internal WritePolicy WritePolicy
    {
        get => _writePolicy ?? _indexes.ToWritePolicy();
        init => _writePolicy = value;
    }

    /// <summary>How much the writer does beyond the data.</summary>
    internal WriteProfile Profile
    {
        get => _profile ?? (Compression == CompressionProfile.Fastest ? WriteProfile.Fastest : WriteProfile.Default);
        init => _profile = value;
    }

    /// <summary><see cref="Hints"/> as the engine reads them; null when there is none.</summary>
    internal IReadOnlyDictionary<string, EncodingHint>? EncodingHints
    {
        get => _hints.IsEmpty ? null : _hints;
        init => _hints = value is null ? ImmutableDictionary<string, EncodingHint>.Empty : value.ToImmutableDictionary(StringComparer.Ordinal);
    }

    /// <summary>The bytes the file's indexes may occupy together, per thousand bytes of data.</summary>
    internal int IndexBudgetPerMille
    {
        get => _budgetPerMille ?? _indexes.BudgetPerMille;
        init => _budgetPerMille = value;
    }

    /// <summary>The encoder of the composite keys the index policy asks for.</summary>
    internal IKeyEncoder? KeyEncoder
    {
        get => _keyEncoder ?? _indexes.KeyEncoder;
        init => _keyEncoder = value;
    }

    /// <summary>Where a locating index's chunk runs wait for their merge; null for the system's temporary directory.</summary>
    internal string? ScratchDirectory { get; init; }

    /// <summary>Whether the runs the writer moves to <see cref="ScratchDirectory"/> are sealed: set for a writer of a session that seals its files.</summary>
    internal bool SealScratch { get; init; }

    /// <summary>
    /// The tap the hashed postings of a column or a path hand their hashes to, by the column's name or the path's text,
    /// instead of writing them: an object the index of its partition covers keeps no postings of its identifiers. Null,
    /// or a null tap, for postings written in the file.
    /// </summary>
    internal Func<string, IHashTap?>? HashTaps { get; init; }

    /// <summary>
    /// What each column's index of where its values lie (<see cref="Indexes.ColumnLocate"/>) is handed to once complete, by
    /// the column's place, its bytes as the file keeps them: the index of the partition an object fills (spec D, 7). Null for
    /// none; the file keeps the index all the same.
    /// </summary>
    internal Func<int, byte[], CancellationToken, ValueTask>? Located { get; init; }

    /// <summary>
    /// The bytes of an identifier's values the place of its hashed postings spans (spec C, 5): a value lies at a unit of
    /// blocks whose rows hold about that many of the column's bytes (<see cref="Indexes.KeyRunOptions.HashedUnitBlocks"/>),
    /// so that a lookup reads that much of the identifier's column for each unit a value lies in, and its postings need
    /// fewer bits a place. 0, the default, places a value at its block. A dataset sets it to its chunk bytes.
    /// </summary>
    internal long HashedUnitBytes { get; init; }

    /// <summary>
    /// The most rows the file will hold, when the caller knows a bound, 0 otherwise: a compaction knows
    /// its inputs' rows. A writer that sizes its chunks (no <see cref="ChunkTargetBytes"/>) then keeps
    /// them long enough that the footer, a node per chunk and column, stays within half the tables a
    /// traversal of it may visit, whatever the bytes per chunk.
    /// </summary>
    internal long RowBound { get; init; }

    /// <summary>
    /// Whether the writer writes the file's table of contents (<see cref="Indexes.ObjectContents"/>): where each column's
    /// chunks lie and their geometry, which a reader of a span of rows reads without the footer, and the sparse index of
    /// its key when one is declared. It then keeps its index directory whatever its policy builds, which may be nothing.
    /// </summary>
    internal bool CarriesContents { get; init; }

    /// <summary>
    /// The encoded bytes the chunks of each top-level column without a target of its own
    /// (<see cref="ColumnChunkTargetBytes"/>) aim at, or 0, the default, for every such column chunked with the file: the
    /// column gathers its rows across the file's chunks until they would encode to that many bytes at the rate its last
    /// chunk compressed, so that a read of a few columns fetches segments of about that size. A dataset's objects set it.
    /// </summary>
    internal int GatheredChunkBytes { get; init; }

    /// <summary>
    /// The canonical bytes the columns that gather may hold together, or 0 for no bound but each column's own: past it, a
    /// column that gathers writes what it holds at its next rows, as if its target were reached. What a compaction job gives
    /// its writer of its budget, which a writer of a dozen columns, each gathering up to sixteen times its target, would pass.
    /// </summary>
    internal long GatheredBytesCeiling { get; init; }

    /// <summary>
    /// The rows after which every column that gathers writes what it holds, or 0 for no bound: the chunks of every column
    /// end together at least that often, where a reader cuts the rows between lanes without a chunk two of them read.
    /// A flush ends such a group too.
    /// </summary>
    internal long GatheredGroupRows { get; init; }

    /// <summary>
    /// The rows below which a batch waits with the ones after it until together they hold that many, or 0 for the writer's
    /// own bound of a few rows: what a compaction gives its writer, whose merge hands it a run of each input at a time, a
    /// series' rows of one input, sixteen rows of metric records, where a writer's call costs what a block's would.
    /// </summary>
    internal int StagedRows { get; init; }

    /// <summary>
    /// What the work the writer is part of tells it of the work's memory, or null for a writer on its own: what a
    /// compaction job gives its writer (<see cref="Writing.WriteRoom"/>). A block it does not admit in flight past the one
    /// that must go goes through once the blocks before it landed; a chunk it does not admit in emission waits for those
    /// before it; the arenas of a writer it does not hold give back the blocks they kept idle. Each changes when, and not
    /// what, the writer writes.
    /// </summary>
    internal Writing.WriteRoom? Room { get; init; }

    /// <summary>
    /// The bytes from which the file keeps a sheet of each top-level column (<see cref="Indexes.ColumnSheet"/>), which a
    /// file's table of contents names, counted before its sheets; null, the default, for none. A dataset's sealed
    /// objects keep them from the size at which its scans read an object's sheets before the object, under which a
    /// question reads the object in the request its sheets would take.
    /// </summary>
    internal long? ColumnSheetBytes { get; init; }

    /// <summary>
    /// Whether a file that keeps sheets also counts each of its columns over its rows (<see cref="Indexes.ColumnCounts"/>);
    /// false, the default, for none. A dataset's objects with a table of contents keep them.
    /// </summary>
    internal bool Counted { get; init; }

    /// <summary>
    /// Whether a file that counts its columns also keeps each one's statistics over its granules (<see cref="Indexes.GranuleStats"/>)
    /// and where each of its values lies, granule by granule (<see cref="Indexes.ColumnLocate"/>); false, the default, for
    /// none. A dataset's objects written in its key's order keep them.
    /// </summary>
    internal bool Granulated { get; init; }

    /// <summary>
    /// The paths the file keeps of its list columns, by emitter (<see cref="Indexes.PathCounts"/>), built as its rows are
    /// written, a region each in the index directory; none by default. A dataset's objects keep those its options declare.
    /// </summary>
    internal IReadOnlyList<PathCountsPlan>? PathCounts { get; init; }

    /// <summary>
    /// What each top-level variant column shreds, by its name: its chunks are written as the reference
    /// stores a shredded variant, the values the shredding names in typed columns. A column not named
    /// is written whole.
    /// </summary>
    internal IReadOnlyDictionary<string, Types.Variants.VariantShredding>? ShreddedVariants { get; init; }

    /// <summary>
    /// The path directory of each top-level variant column, by its name, counted from the rows the file
    /// will hold: each rides in the index directory, whatever the policy builds.
    /// </summary>
    internal IReadOnlyDictionary<string, Indexes.VariantDirectory>? VariantDirectories { get; init; }

    /// <summary>
    /// Whether the writer counts the paths of each top-level variant column as it takes the rows, on another lane while it
    /// encodes them, and writes their directory, a group of rows a block (<see cref="VariantDirectories"/>): what an append
    /// to a dataset does, which reads its rows nowhere else. A column whose directory is declared is not counted.
    /// </summary>
    internal bool CountsPaths { get; init; }

    /// <summary>
    /// The chunks of a page of a file's chunk directories, those that hold more than a page laid in pages
    /// (<see cref="global::Vorticity.Indexes.SliceChunks.PagedVersion"/>): <see cref="global::Vorticity.Indexes.SliceChunks.DefaultPageEntries"/>. Lowered by tests,
    /// so that objects of a few chunks lay their directories in pages as a day's do.
    /// </summary>
    internal int ChunkPageEntries { get; init; } = global::Vorticity.Indexes.SliceChunks.DefaultPageEntries;

    /// <summary>What the chunk runs may hold in memory before they move to <see cref="ScratchDirectory"/>.</summary>
    internal long ScratchMemoryBytes { get; init; } = IndexWriter.DefaultScratchMemoryBytes;

    /// <summary>
    /// The bits of a hash hashed postings tell their buckets apart by, or -1 for as many as <see cref="RowBound"/> calls for:
    /// set by tests, to cut a few rows' pairs into many buckets without the chunks a bound sizes.
    /// </summary>
    internal int HashedBucketBits { get; init; } = -1;

    /// <summary>The row span above which a sorted run writes its rows at 64 bits.</summary>
    internal long WideRowsAbove { get; init; } = uint.MaxValue;

    /// <summary>When a locating run's segment table goes to fence pages, and how large they are.</summary>
    internal FenceShape Fences { get; init; } = FenceShape.Default;

    /// <summary>
    /// Whether the budget spares the required indexes when they alone are over it: they keep
    /// their first claim on it and are written, and the report says what they cost, where the
    /// write would otherwise fail. What an index a structure cannot be read without asks for: a
    /// dataset's declared identifiers keep their hashed postings, which a lookup reads in place of
    /// the object's rows, whatever share of the data they take.
    /// </summary>
    internal bool BudgetSparesRequired { get; init; }

    /// <summary>
    /// The columns whose indexes the budget never abandons, though they are not required: the ones a
    /// dataset was given, which every writer of it builds whatever its own budget says, since they
    /// were asked for by name. Another reason not to build one, such as a block of too few distinct
    /// values, still leaves it out without failing the write.
    /// </summary>
    internal IReadOnlySet<string>? BudgetSpares { get; init; }

    /// <summary>Whether the chooser reads a list's elements from their ingest blocks.</summary>
    internal bool ElementStatistics { get; init; } = true;

    /// <summary>
    /// Whether the file keeps a zone map of each column over its blocks, which a filter prunes by and an open parses: true
    /// by default; false for a file always read whole, such as a partial's.
    /// </summary>
    internal bool Zones { get; init; } = true;

    /// <summary>
    /// Whether a file whose rows all lie in one zone keeps its columns' zone maps: true by default. A map of one zone says
    /// of each column what the file's statistics say of it, in a segment a column and a layout node around each, 9.2 KB of
    /// a file of 22 columns whatever its rows. False leaves them out of a file that writes its statistics, as a dataset
    /// does for its objects, which its entries' summaries rule out before any is opened.
    /// </summary>
    internal bool ZoneMapsOfOneZone { get; init; } = true;

    /// <summary>
    /// Whether a file with a table of contents whose rows all lie in one granule keeps the geometry of its chunks
    /// (<c>vorticity.marks.v1</c>): true by default. The geometry lets a read take a few granules of a chunk, and a file of
    /// one granule has no part to take: 2 KB of a file of 22 columns. False leaves it out, as a dataset does for the
    /// objects its appends write.
    /// </summary>
    internal bool MarksOfOneGranule { get; init; } = true;

    /// <summary>
    /// Whether a file with a table of contents that ends within what an open reads first, 64 KiB, holds that table itself,
    /// as the postscript metadata entry <c>vorticity.contents</c>: false by default. The read that opens such a file brings
    /// it whole, its table with it, so the entry a dataset keeps of it names its schema and its rows alone, where the
    /// table took 0.7 KB of every leaf a commit rewrites. The schema is named by its hash there, the file holding its dtype.
    /// </summary>
    internal bool ContentsInFile { get; init; }

    /// <summary>
    /// Whether the sparse index of the key may code its texts unpadded (Indexes.KeyCoding.UnpaddedTexts), which it does when
    /// that takes fewer bytes: true by default; false keeps the row encoding's keys, for a test that writes both codings.
    /// </summary>
    internal bool UnpaddedKeyIndex { get; init; } = true;

    /// <summary>
    /// What a partial's file is written with (<see cref="AggregationPartial"/>): read whole at each question it serves, it
    /// keeps no zone map, no statistics and no index, which an open would parse for nothing.
    /// </summary>
    internal static VortexWriteOptions Partial { get; } = new VortexWriteOptions { WriteStatistics = false, Zones = false, WritePolicy = WritePolicy.None };

    /// <summary>Whether the writer may pick an encoding per column chunk.</summary>
    internal bool Compress
    {
        get => Compression != CompressionProfile.None;
        init => Compression = value ? (Compression == CompressionProfile.None ? CompressionProfile.Auto : Compression) : CompressionProfile.None;
    }

    /// <summary><see cref="WriteStatistics"/>, as the engine names it.</summary>
    internal bool FileStatistics
    {
        get => WriteStatistics;
        init => WriteStatistics = value;
    }

    /// <summary>Rows per chunk, as a multiple; null writes one chunk per call, which only the engine's own tests ask for.</summary>
    internal int? RowBlockSize
    {
        get => _oneChunkPerWrite ? null : _blockRows;
        init
        {
            _oneChunkPerWrite = value is null;
            if (value is { } rows)
            {
                BlockRows = rows;
            }
        }
    }

    /// <summary>Canonical bytes to accumulate before a chunk is emitted; null for no byte threshold.</summary>
    internal long? DataBlockTargetBytes
    {
        get => _noByteTarget ? null : _chunkTargetBytes;
        init
        {
            _noByteTarget = value is null;
            if (value is { } bytes)
            {
                ChunkTargetBytes = (int)Math.Min(bytes, int.MaxValue);
            }
        }
    }

    /// <summary>Whether the writer sizes the chunks, no byte target having been set.</summary>
    internal bool AutomaticChunks => !_noByteTarget && _chunkTargetBytes == 0;

    /// <summary>These options with <see cref="Identity"/> pinned to <paramref name="identity"/>.</summary>
    internal VortexWriteOptions WithIdentity(Guid identity) => this with { Identity = identity };

    /// <summary>These options with a different index policy.</summary>
    internal VortexWriteOptions WithIndexes(WritePolicy indexes)
    {
        ArgumentNullException.ThrowIfNull(indexes);
        return this with { WritePolicy = indexes };
    }

    /// <summary>A copy with the four things an append decides from the file.</summary>
    internal VortexWriteOptions ForAppend(int rowBlockSize, WritePolicy indexes, bool fileStatistics, int budgetPerMille) =>
        this with
        {
            WritePolicy = indexes,
            IndexBudgetPerMille = budgetPerMille,
            FileStatistics = fileStatistics,
            RowBlockSize = rowBlockSize,
        };
}
