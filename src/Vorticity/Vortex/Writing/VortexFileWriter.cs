using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Editions;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.File;
using Vorticity.Indexes;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Serialization.FlatBuffers;
using Vorticity.Serialization.Schemas;
using Vorticity.Types;
using Vorticity.Types.Numerics;
using Vorticity.Types.Serialization;
using Vorticity.Types.Variants;
using Vorticity.Writing;

namespace Vorticity;

/// <summary>
/// Writes a Vortex file in a single forward pass. Rows arrive through the writer's builder, as
/// records, or as batches; whole blocks are sealed into chunks and encoded on the calling thread,
/// and <see cref="FlushAsync"/> hands the encoded bytes to the sink. The layout, footer and
/// postscript can only be written once every segment's offset is known, so they belong to
/// <see cref="CompleteAsync"/> and the sink never has to seek.
/// </summary>
/// <remarks>
/// A writer is used by one thread at a time. Disposing it without <see cref="CompleteAsync"/>
/// abandons the file, as <see cref="Abandon"/> does. A write that fails or is cancelled while blocks
/// of it are in flight, as those of a table of several columns are, gives the file up: every later
/// call throws <see cref="InvalidOperationException"/>, and only the disposal is left.
/// </remarks>
public sealed partial class VortexFileWriter : IAsyncDisposable, IChunkLedger, IPieceWork
{
    /// <summary>
    /// The root fields whose scratch a step keeps on the stack, a kibibyte of indexes: a schema wider takes a pooled block,
    /// since the fields are the caller's and a stack sized by them overflows at a few hundred thousand.
    /// </summary>
    private const int StackFields = 256;

    private readonly ISegmentSink _sink;
    private readonly DType _schema;
    private readonly int _fieldCount;
    private readonly EncodingDictionary _arrayEncodings;
    private readonly EncodingDictionary _layoutEncodings;

    /// <summary>
    /// Where every segment written so far lies, which the footer lists in one vector: a block grown in
    /// the pool and given back when the writer is disposed, held by its bytes, its count beside them.
    /// </summary>
    private byte[]? _segmentBytes;
    private int _segmentCount;

    /// <summary>The segments written so far.</summary>
    private Block<SegmentSpec> Segments => Block<SegmentSpec>.Over(_segmentBytes, _segmentCount);

    /// <summary>Per root field, the segment index of each batch's column.</summary>
    private readonly AppendList<int>[] _columnSegments;

    /// <summary>
    /// The metadata of the chunks' flat layouts that carry any, by root field and chunk: the array
    /// tree inlined, for a tree that declares no buffer.
    /// </summary>
    private FlatMetadataTable _flatMetadata;

    /// <summary>Per root field, what each chunk's values were written as, for the report.</summary>
    private readonly AppendList<string>[] _written;

    /// <summary>Per batch, its row count; every field's chunk list has the same shape.</summary>
    private readonly AppendList<long> _chunkRows = new();

    /// <summary>Per root field, the state machine that summarizes it block by block.</summary>
    private readonly ColumnWriter[] _columns;

    /// <summary>Scratch for one batch's field nodes, so the ingest loop allocates none.</summary>
    private readonly int[] _fieldNodes;

    private readonly bool _isTabular;

    /// <summary>
    /// The validity of a root that is a nullable struct, whose rows may each be absent, taken as the rows come and written at
    /// completion as the root struct's first child, before the columns; null for any other root. No column of such a root
    /// carries statistics, zone maps or indexes, which its values beneath an absent row would falsify. One reference, which
    /// every other writer pays as eight bytes.
    /// </summary>
    private readonly RootValidity? _rootValidity;

    private readonly bool _compress;
    private readonly VortexEdition _target;

    /// <summary>Rows a chunk is a multiple of, or 0 when one call is one chunk.</summary>
    private readonly int _rowBlock;

    /// <summary>
    /// Rows per block, which is the zone length. A block is counted from row 0 of the file and owes
    /// nothing to the caller's batching. Zero means the batch is the block, and the zone map then
    /// needs the uniformity check <see cref="TryZoneLength"/> makes.
    /// </summary>
    private readonly int _blockRows;

    /// <summary>Rows already folded into the open block, below <see cref="_blockRows"/>.</summary>
    private int _blockFilled;

    /// <summary>Blocks the chunks emitted so far have consumed; the next chunk starts here.</summary>
    private int _emittedBlocks;

    /// <summary>
    /// (Column chunk, field) pairs the chooser had to measure itself because the block range handed
    /// to it did not cover them. The fallback is silent, so only this counter can catch it.
    /// </summary>
    internal long ChunksWithoutStatistics => _chunksWithoutStatistics;

    private long _chunksWithoutStatistics;

    /// <summary>
    /// List chunks whose elements the chooser counted itself, because their blocks did not name
    /// exactly the elements the chunk writes — the elements' counterpart of
    /// <see cref="ChunksWithoutStatistics"/>, and silent for the same reason.
    /// </summary>
    internal long ElementChunksWithoutStatistics => _elementChunksWithoutStatistics;

    private long _elementChunksWithoutStatistics;

    private readonly bool _elementStatistics;

    /// <summary>Column <paramref name="field"/>'s ingest state.</summary>
    internal ColumnWriter ColumnState(int field) => _columns[field];

    bool IChunkLedger.ElementsServe => _elementStatistics;

    void IChunkLedger.ElementsUnserved() => Atomic.Increment(ref _elementChunksWithoutStatistics);

    /// <summary>Whether the chooser prices each column by its bytes alone, as <see cref="CompressionProfile.Smallest"/> asks.</summary>
    private bool _sizeFirst;

    /// <summary>The zstd level of the columns zstd takes, as <see cref="VortexWriteOptions.ZstdLevel"/> sets it; 0 for the default.</summary>
    private int _zstdLevel;

    /// <summary>Each top-level column's zstd level, as <see cref="VortexWriteOptions.ZstdLevels"/> sets it, 0 for the file's; null for none set.</summary>
    private int[]? _zstdLevels;

    /// <summary>The zstd level of column <paramref name="field"/>'s frames: its own, or 0 for the file's.</summary>
    private int ZstdLevelOf(int field) => _zstdLevels is { } levels && field < levels.Length ? levels[field] : 0;

    bool IChunkLedger.SizeFirst => _sizeFirst;

    /// <summary>
    /// (Column chunk, field) pairs of a comparable kind whose distinct table could not answer, so the
    /// chooser walked the chunk to build the dictionary it would otherwise have read off the table.
    /// The walk is byte-identical to the table, so a table that stopped serving would cost a second
    /// pass without changing a byte.
    /// </summary>
    internal long ChunksWithoutTable => _chunksWithoutTable;

    private long _chunksWithoutTable;

    /// <summary>
    /// (Column chunk, field) pairs whose distinct table answered: the dictionary was read off the
    /// table rather than walked for. The positive half of <see cref="ChunksWithoutTable"/>, since a
    /// table that never runs leaves that counter at zero too.
    /// </summary>
    internal long ChunksFromTable => _chunksFromTable;

    private long _chunksFromTable;

    /// <summary>Batches whose columns were ingested on several threads.</summary>
    internal int BatchesIngestedAcross { get; private set; }

    /// <summary>Batches whose variant columns' keys were written in groups apart, each on a thread of its own.</summary>
    internal int BatchesKeysApart { get; private set; }

    /// <summary>
    /// Once the file is completed, the bytes from its first structure an open reads to its end: what an
    /// open asking for that many reads in one request. 0 before.
    /// </summary>
    internal long TailBytes { get; private set; }

    /// <summary>The bytes of the column chunks, once the file is completed: its data, without its indexes.</summary>
    internal long DataBytes => _writtenBytes.Data;

    /// <summary>
    /// What a reader holds of the file while it reads its rows in their order, besides its batches, at most: for each
    /// column its two heaviest neighbouring chunks, each the chunk's bytes and what a read of a part of it decodes whole
    /// (<see cref="ColumnWriter.OpenBytes"/>), and each object dictionary, its bytes and its values. What a merge counts
    /// the file at as one of its inputs, which the entry a dataset keeps of it says.
    /// </summary>
    /// <remarks>
    /// A reader holds a chunk of each column at once, and two of a column while it crosses from one to the next; every
    /// column crosses at the same row where a group of rows ends, so the sum counts two of each.
    /// </remarks>
    internal long OpenBytes
    {
        get
        {
            long bytes = _sharedOpenBytes;
            foreach (ColumnWriter column in _columns)
            {
                bytes += column.OpenBytes;
            }

            return bytes;
        }
    }

    // What the object dictionaries hold open, their segments and their values decoded.
    private long _sharedOpenBytes;

    /// <summary>
    /// What a reader's batches of the rows written weigh decoded, which a merge sizes its inputs' batches by: the
    /// canonical bytes of the rows, the bytes their texts name counted and not the heaps their batches kept, less the texts
    /// a column written against a dictionary or in runs keeps once, which a batch names by views into what the reader
    /// holds open (<see cref="OpenBytes"/>), and more what a shredded variant's typed columns and values decode to, beside
    /// the rows a reader puts back together from them (<see cref="ArrayBlobWriter.BlobLease.PastNamed"/>).
    /// </summary>
    internal long DecodedBytes => Math.Max(0, Atomic.Read(ref _decodedBytes));

    // Added to as rows are taken, on the flow that hands them over, and taken from as a chunk is written, on the flow
    // that writes the file.
    private long _decodedBytes;

    /// <summary>
    /// Once a file that carries a table of contents (<see cref="VortexWriteOptions.CarriesContents"/>) is
    /// completed, its table (<see cref="Indexes.ObjectContents"/>), for the entry a dataset keeps of it: what a
    /// reader of a few spans of its rows needs with no open. Null for a file without one.
    /// </summary>
    internal byte[]? TableOfContents { get; private set; }

    /// <summary>
    /// Once the file is completed, whether it holds its table of contents itself, under the metadata key
    /// <see cref="Indexes.ObjectContents.MetadataKey"/> (<see cref="VortexWriteOptions.ContentsInFile"/>): a file that ends
    /// within what an open reads first.
    /// </summary>
    internal bool TableInFile { get; private set; }

    /// <summary>
    /// What follows the footer of a file at most, but for its metadata entries: its identity, its postscript and its end.
    /// A postscript of a file with a few metadata entries takes some 300 bytes.
    /// </summary>
    private const int EndSlackBytes = 2_048;

    // The table of contents of a file that carries one, built once its regions are written, before the directory's.
    private ObjectContents? _contents;

    /// <summary>The chunks of each top-level column's data, by its place: one a segment it wrote.</summary>
    private long[] ColumnChunks()
    {
        long[] chunks = new long[_isTabular ? _fieldCount : 0];
        for (int field = 0; field < chunks.Length; field++)
        {
            chunks[field] = _columnSegments[field].Count;
        }

        return chunks;
    }

    /// <summary>
    /// What each top-level column's values cost the processor, as the table of contents keeps it
    /// (<see cref="ObjectContents.ColumnClasses"/>): a column's count of classes, then for each its units over the file's
    /// rows in 256ths, rounded up, shifted past the class.
    /// </summary>
    private uint[] ColumnClasses()
    {
        if (_classUnits is not { } units || _rowCount <= 0)
        {
            return [];
        }

        List<uint> classes = new List<uint>(units.Length);
        for (int field = 0; field < units.Length / ChunkClasses.Count; field++)
        {
            int count = classes.Count;
            classes.Add(0);
            for (int kind = 0; kind < ChunkClasses.Count; kind++)
            {
                long held = units[(field * ChunkClasses.Count) + kind];
                if (held > 0)
                {
                    ulong share = (((ulong)held * 256) + (ulong)_rowCount - 1) / (ulong)_rowCount;
                    classes.Add((uint)Math.Min(share, uint.MaxValue >> 3) << 3 | (uint)kind);
                    classes[count]++;
                }
            }
        }

        return [.. classes];
    }

    /// <summary>
    /// The table of contents of a file: its rows, its key's sparse index, its chunk directories, its variant columns' path
    /// directories.
    /// </summary>
    private ObjectContents Contents(
        IndexSegment? keyIndex, IndexSegment? keyPages, SliceChunks chunks, IndexSegment[] directories, List<(int Field, IndexSegment Region)> pathDirectories, ChunkPaging? paging,
        List<(int Field, IndexSegment Region)> sheets, List<(int Field, IndexSegment Region)> counts, List<(int Field, int[] Measures, bool LeavesOut)> carried,
        List<(int Field, IndexSegment Region)> sketches,
        List<(int Field, IndexSegment Region)> granuleStats, long[] listed, long[] single, List<(int Component, IndexSegment Region, long SingleRows)> keyRuns,
        List<(int Field, IndexSegment Region)> granuleHistograms, List<(int Field, IndexSegment Region)> locates,
        List<(int Field, string Key, Types.Variants.PathClass Class, IndexSegment Region)> pathLocates,
        List<(int Field, string Key, Types.Variants.PathClass Class, IndexSegment Region)> pathStats, List<long> pathSingle,
        long[] columnBytes, long[] columnChunks, IndexSegment[] marks, ColumnDictionary?[] dictionaries) =>
        new ObjectContents(Types.Serialization.DTypeFlatBuffers.Serialize(_schema), chunks.Encodings, _rowCount, directories, pathDirectories)
        {
            KeyIndex = keyIndex,
            KeyPages = keyPages,
            Paging = paging,
            Sheets = sheets,
            Counts = counts,
            Carried = carried,
            Sketches = sketches,
            GranuleStats = granuleStats,
            GranuleHistograms = granuleHistograms,
            Locates = locates,
            PathLocates = pathLocates,
            PathGranuleStats = pathStats,
            PathSingleRows = pathSingle,
            ColumnBytes = columnBytes,
            ColumnChunks = columnChunks,
            ColumnClasses = ColumnClasses(),
            ColumnWholeBytes = _isTabular && _wholeBytes is { } whole ? whole : [],
            PureGranuleRows = granuleStats.Count > 0 ? PureGranuleRows() : -1,
            ListedRows = listed,
            SingleRows = single,
            KeyRuns = keyRuns,
            Marks = marks,
            Dictionaries = dictionaries,
        };

    /// <summary>
    /// The entries of the locating indexes as the table of contents names them: each on the field of the root its path
    /// starts with, the root's own for none, with the key of a variant column it lies on and the bytes of its segments, at
    /// its region in the file, the directory written at <paramref name="offset"/>
    /// with the bytes <paramref name="directory"/>, where <paramref name="located"/> says each lies; null for none.
    /// </summary>
    private static LocatingEntry[]? Locating(List<(IndexEntry Entry, int Start, int Length)> located, byte[] directory, long offset)
    {
        if (located.Count == 0)
        {
            return null;
        }

        LocatingEntry[] entries = new LocatingEntry[located.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            (IndexEntry entry, int start, int length) = located[i];
            long bytes = entry.WrittenBytes;
            foreach (IndexRun run in bytes > 0 ? [] : entry.Runs)
            {
                foreach (IndexSegment payload in run.Payload)
                {
                    bytes += payload.Length;
                }
            }

            entries[i] = new LocatingEntry(
                entry.ColumnPath.Count > 0 ? entry.ColumnPath[0] : IndexDirectory.RootColumn,
                entry.Kind,
                IndexSegment.Of(offset + start, directory.AsSpan(start, length), 0))
            {
                Key = entry.VariantPath is { Count: > 0 } keys ? string.Join(Compute.VariantFieldExpr.NestedKeys, keys) : null,
                Bytes = bytes,
            };
        }

        return entries;
    }

    /// <summary>
    /// (Column chunk, field) pairs whose bit-packing was priced from the ingested width histograms
    /// rather than from a walk of the chunk, the columns' children included. The width counterpart
    /// of <see cref="ChunksFromTable"/>.
    /// </summary>
    internal long ChunksFromWidths
    {
        get
        {
            long served = 0;
            for (int column = 0; column < _fieldCount; column++)
            {
                served += _columns[column].WidthsServed;
            }

            return served;
        }
    }

    /// <summary>Canonical bytes to accumulate before emitting, or 0 for no byte threshold.</summary>
    private readonly long _blockBytes;

    /// <summary>
    /// The canonical bytes of its widest column a chunk the writer sizes holds, about what the
    /// reference writes a column chunk as. A chunk of a column is what a read fetches of it, so a
    /// selective read, or one over a remote source, brings in little more than it wants; and at
    /// eight bytes a value it is sixteen blocks, past the knee of the fixed cost a reader pays per
    /// chunk and column -- the blob parsed, the decoders set up, a dictionary's values decoded.
    /// </summary>
    internal const long AutomaticColumnBytes = 1L << 20;

    /// <summary>
    /// The most blocks a chunk the writer sizes holds, however narrow its columns: a chunk that an
    /// encoding without ranges decodes whole for one row stays bounded.
    /// </summary>
    internal const int AutomaticChunkMaxBlocks = 128;

    /// <summary>
    /// The canonical bytes of all its columns a chunk the writer sizes holds at most: what the
    /// writer keeps in transit stays bounded however many columns a row has.
    /// </summary>
    internal const long AutomaticChunkBytes = 64L << 20;

    /// <summary>Whether the writer sizes the chunks, the options having set no byte target.</summary>
    private bool _automaticChunks;

    /// <summary>The fewest blocks a chunk holds, from the file's row bound (<see cref="LeastChunkBlocks"/>); 0 for none.</summary>
    private long _leastChunkBlocks;

    /// <summary>Whether the schema holds a list or a map, so a chunk may share a batch's children.</summary>
    private readonly bool _mayShareChildren;

    /// <summary>
    /// The two arenas the accumulation ping-pongs between: a block's remainder is copied into the
    /// other one before the first is reset, since one arena would mean resetting storage the
    /// remainder still views.
    /// </summary>
    private ScanContext?[]? _transit;
    private int _current;
    private readonly List<int> _pending = [];

    /// <summary>Scratch for the nodes a block carries forward; reused so a block allocates none.</summary>
    private readonly List<int> _carry = [];

    /// <summary>
    /// The small batches waiting, made at the first one. Held one by one, a chunk that comes as
    /// one-row batches would be a node a row in transit: records its arena keeps for good, and that
    /// many nodes to concatenate when the chunk goes out.
    /// </summary>
    private Staging? _staging;

    /// <summary>Whether every leaf of the schema is fixed-width, which sets the rows a batch waits below: <see cref="StageBelow"/>.</summary>
    private readonly bool _fixedWidth;

    /// <summary>
    /// By column, the rows a column with a chunk target of its own gathers across the file's chunks,
    /// null for a column chunked with the file; null when every column is.
    /// </summary>
    private Gathering?[]? _gathering;

    /// <summary>The rows after which every column that gathers writes what it holds, or 0 (<see cref="VortexWriteOptions.GatheredGroupRows"/>).</summary>
    private long _groupRows;

    /// <summary>The encoded bytes the columns that gather aim their chunks at, or 0 (<see cref="VortexWriteOptions.GatheredChunkBytes"/>).</summary>
    private long _gatheredBytes;

    /// <summary>The canonical bytes the columns that gather may hold together, or 0 (<see cref="VortexWriteOptions.GatheredBytesCeiling"/>).</summary>
    private long _gatheredCeiling;

    /// <summary>The canonical bytes the columns that gather hold together now, which lanes add to side by side.</summary>
    private long _gatheredHeld;

    /// <summary>
    /// Whether <paramref name="gathering"/> writes what it holds: its target reached, or the columns together past their
    /// ceiling as they stood when the chunk began, and it the column that held the most then (<see cref="Over"/>).
    /// </summary>
    /// <remarks>
    /// Read as the columns gathered, the total moved under the items of a chunk compressed side by side: which column
    /// crossed the ceiling depended on the order the lanes took them, and an object's bytes changed by a few hundred from one
    /// run to the next at one degree (2026-11-16). Taken before the chunk, the decision is the rows' alone.
    /// </remarks>
    private bool DueOrOver(Gathering gathering) => gathering.Due || ReferenceEquals(gathering, _over);

    /// <summary>
    /// The column that writes its chunk early in the chunk of the file under way: the one that held the most when the chunk
    /// began, if the columns together then held past their ceiling; null otherwise. Set by <see cref="Over"/>.
    /// </summary>
    private Gathering? _over;

    /// <summary>
    /// Decides, before a chunk of the file is gathered, which column writes its chunk early (<see cref="_over"/>): from what
    /// the columns and the chunks compressed ahead held then, the same whatever the lanes do next.
    /// </summary>
    private void Over()
    {
        _over = null;
        if (_gatheredCeiling <= 0 || _gathering is not { } gathering || Atomic.Read(ref _gatheredHeld) <= _gatheredCeiling)
        {
            return;
        }

        foreach (Gathering? column in gathering)
        {
            if (column is { Rows: > 0 } && (_over is null || column.Held > _over.Held))
            {
                _over = column;
            }
        }
    }

    /// <summary>The rows the columns that gather took since their chunks last ended together.</summary>
    private long _groupTaken;

    /// <summary>The bytes from which the file keeps the sheets it gathers, or null (<see cref="VortexWriteOptions.ColumnSheetBytes"/>).</summary>
    private long? _sheetBytes;

    // The rows staged before, going through on a lane of their own while the next ones stage (FlyAsync): their task, null
    // when none flies, and their staging, which the rows after the next ones stage in once they landed (LandAsync).
    private Task? _flight;
    private Staging? _flying;
    private Staging? _landed;

    /// <summary>The staged batches that went through on a lane of their own while the caller staged the next ones.</summary>
    internal int BatchesFlown { get; private set; }

    /// <summary>By column, what a variant column shreds, null for a column written whole; null when none shreds.</summary>
    private VariantShredding?[]? _shredding;

    /// <summary>By column, where a shredded object's keys lie as its chunks are written; null when none shreds an object.</summary>
    private VariantPathMap.Builder?[]? _pathMaps;

    /// <summary>By column, the path directory of a variant column; null when none has one.</summary>
    private VariantDirectory?[]? _directories;

    /// <summary>
    /// By column, the census of a variant column's paths the writer counts as it takes the rows, for its directory
    /// (<see cref="VortexWriteOptions.CountsPaths"/>); null when it counts none. Each counts groups of a block's rows.
    /// </summary>
    private PathCensus?[]? _census;

    /// <summary>
    /// The paths of the list columns the options declare, by emitter (<see cref="VortexWriteOptions.PathCounts"/>), each fed
    /// every row in the order the file holds them; null when it keeps none.
    /// </summary>
    private PathCountsBuilder[]? _paths;

    /// <summary>Folds <paramref name="rows"/> rows, their top-level columns at <paramref name="fieldNodes"/>, into the paths the file keeps.</summary>
    private void FeedPaths(CanonicalArena arena, ReadOnlySpan<int> fieldNodes, int rows)
    {
        if (_paths is { } paths)
        {
            foreach (PathCountsBuilder builder in paths)
            {
                builder.Feed(arena, fieldNodes, rows);
            }
        }
    }

    /// <summary>
    /// By column, the censuses of the lanes that count slices of a call's rows beside the column's own, merged into it in
    /// order (<see cref="CountedPathsAsync"/>); null until a call is cut in slices.
    /// </summary>
    private PathCensus?[][]? _sliceCensus;

    /// <summary>By column, the shredded keys whose values are counted block by block; null when no column shreds one.</summary>
    private (int Index, string Key, Types.Variants.PathClass Class)[]?[]? _countedKeys;

    /// <summary>By column, the counts of its shredded keys over the chunk being written, emptied for each (BoundsFor).</summary>
    private ChunkBlockBounds?[]? _chunkBounds;

    /// <summary>By column, the block statistics of its shredded keys as its chunks are written.</summary>
    private VariantBlockStats.Builder?[]? _blockStats;

    /// <summary>The bytes a text bound of a key's block statistics keeps, the zones' own.</summary>
    private int _variantTextBound;

    // The chunks of a page of the chunk directories laid in pages (VortexWriteOptions.ChunkPageEntries).
    private int _chunkPageEntries = SliceChunks.DefaultPageEntries;

    /// <summary>The rows past which the batches waiting go through the writer, as one.</summary>
    private const int StagedRows = 256;

    /// <summary>
    /// The rows from which a batch's ingest is spread over the writer's threads, a block's at most: what a batch that tops up
    /// the block in transit holds, a block less the rows already there. At a block exactly, the batches a compaction's merge
    /// gathers ingested on one thread, each a few rows short of it. A fan costs some ten microseconds, under a twentieth of
    /// what this many rows cost its columns at half a microsecond a row (estimate, 2026-11-16).
    /// </summary>
    private const int AcrossRows = 1_024;

    // The rows a batch waits below, and the waiting ones go through past, when the writer's caller says
    // (VortexWriteOptions.StagedRows); 0 for the writer's own bounds.
    private int _stagedRows;

    /// <summary>
    /// Whether the writer's arenas keep their blocks from one use to the next: while there is room for more than they hold, and
    /// nobody waits for memory they could give back. Read by each arena's owner where it resets it, a lane's workspace, a staging, an index's keys, which then keeps
    /// its blocks or gives them back.
    /// </summary>
    /// <remarks>
    /// Kept, the blocks spare their owner the pool and the budget at each use: given back each time, those of the leaves
    /// and of the indexes' keys took a consolidation of log records from 4.6 to 5.4 s to 7.3 to 8.1 s. But they are what a
    /// writer holds past its share when the room is short: 70 to 100 MiB of the 339 to 358 a consolidation's writer held
    /// under 2 GiB at degree 14, for a share of 269 (2026-11-21). A writer past its budget has nobody wait, being refused
    /// nothing: of 600 columns under 64 MiB, a block's worth of rows weighing 81 MB, two stagings held 200 MB each, half of it idle.
    /// </remarks>
    internal bool KeepsBlocks => _memory.HasRoom;

    /// <summary>The blocks the line sent through only once the blocks before them landed, the memory of the work not admitting more in flight.</summary>
    internal int FlightsHeldBack { get; private set; }

    /// <summary>
    /// Whether the writer takes its caller's rows a block at a time, as a merge hands its writer its blocks: a table of several
    /// columns cut into chunks by their bytes, whose caller stages nothing of its own. Its blocks go through its line, several
    /// at once, on more than one lane, and one after another on one; a call of a block or more is cut into blocks
    /// (<see cref="WriteInBlocksAsync"/>). The same at any degree, so that the file is too.
    /// </summary>
    private bool _blocksExactly;

    /// <summary>The bytes past which they go whatever their rows, so that batches of large values wait for few others.</summary>
    private const long StagedBytes = 64 << 10;

    private long _pendingRows;
    private long _pendingBytes;

    // Whether the rows the write under way takes are a lent block's records over its caller's buffers, holding nothing of their
    // own (Staging.BorrowsOnly): those that wait in transit are held over the same buffers (Hold).
    private bool _borrowing;

    // The places in _pending of the rows held over a caller's buffers, copied before the call that lent them returns.
    private readonly List<int> _borrowedPending = [];
    private int[]? _zoneSegments;
    private byte[][]? _zoneMetadata;
    private long _rowCount;
    private bool _started;

    /// <summary>Whether the writer takes no more rows: completed, completing, or abandoned.</summary>
    private bool _completed;

    /// <summary>Whether the footer went out and the sink accepted it: the file is whole.</summary>
    private bool _finished;
    private bool _abandoned;

    /// <summary>
    /// Whether a write failed with blocks of it in flight, which let the chunks in emission go: the file can only be abandoned.
    /// </summary>
    private bool _givenUp;

    /// <summary>The file an append continues, which an abandon truncates back to <see cref="_appendOrigin"/>.</summary>
    private string? _appendedPath;
    private long _appendOrigin;

    /// <summary>The pipe over the file this writer opened, which it completes or abandons.</summary>
    private FilePipeWriter? _filePipe;

    /// <summary>The caller's pipe, which the writer completes when the file is whole and fails when it is abandoned.</summary>
    private System.IO.Pipelines.PipeWriter? _callerPipe;

    /// <summary>
    /// The store's put of what a writer to a location writes into its pipe: completing the file waits
    /// for it, so that the object is there when the writer says the file is; abandoning the file fails
    /// the pipe, which the put gives up on.
    /// </summary>
    private Task? _upload;

    /// <summary>Cancels <see cref="_upload"/> when the file is abandoned, its requests in flight with it.</summary>
    private CancellationTokenSource? _uploadAbandoned;

    /// <summary>Whether the sink has been closed, one way or the other.</summary>
    private bool _sinkClosed;

    /// <summary>The user metadata the postscript carries, in the order it is written.</summary>
    private KeyValuePair<string, ReadOnlyMemory<byte>>[] _metadata = [];
    // Shared, because nothing writes to them and the sink takes memory rather than a span.
    private static readonly byte[] Padding = new byte[VortexLimits.MaxAlignment];
    private static readonly byte[] Magic = VortexFileFormat.MagicBytes.ToArray();
    private readonly bool _fileStatistics;

    /// <summary>Whether the file keeps its columns' zone maps (<see cref="VortexWriteOptions.Zones"/>).</summary>
    private bool _zones = true;

    /// <summary>Whether it keeps them when one zone holds its rows (<see cref="VortexWriteOptions.ZoneMapsOfOneZone"/>).</summary>
    private bool _zoneMapsOfOneZone = true;

    /// <summary>Whether it keeps its chunks' geometry when one granule holds its rows (<see cref="VortexWriteOptions.MarksOfOneGranule"/>).</summary>
    private bool _marksOfOneGranule = true;

    /// <summary>Whether a file that ends within the first read holds its table of contents (<see cref="VortexWriteOptions.ContentsInFile"/>).</summary>
    private bool _contentsInFile;

    /// <summary>Whether the key's sparse index may code its texts unpadded (<see cref="VortexWriteOptions.UnpaddedKeyIndex"/>).</summary>
    private bool _unpaddedKeyIndex = true;

    /// <summary>The identity the options pinned, or null for a fresh one.</summary>
    private readonly Guid? _identity;
    // Null when the policy asks for nothing, so such a write allocates none of the index machinery.
    private readonly IndexWriter? _indexes;

    // The geometry of each column's chunks, collected as their blobs are written, for a file that carries a table of
    // contents: what a reader of a few granules needs before their bytes (ColumnMarks); null for a file that carries none.
    private List<ChunkGeometry>[]? _geometry;
    private ChunkGeometryBuilder? _geometryBuilder;

    // The units each column's values cost the processor, by class (ChunkClasses), a column's classes after the other's,
    // added as their chunks' blobs are written, for a file that carries a table of contents; null for one that carries none.
    private long[]? _classUnits;

    // The bytes of each column's chunks that a read of a part of one reads whole (ChunkGeometryBuilder.WholeOf), added as their
    // blobs are written, for a file that carries a table of contents; null for one that carries none.
    private long[]? _wholeBytes;

    // Whether the file carries a table of contents (VortexWriteOptions.CarriesContents).
    private bool _carriesContents;

    // What each column's index of where its values lie is handed to once complete (VortexWriteOptions.Located); null for none.
    private Func<int, byte[], CancellationToken, ValueTask>? _located;

    // The sparse index of the file's key the caller declared, built and written at completion; null for none, which every
    // write but a dataset's sorted object's is, so that the writer carries a reference for it alone.
    private DeclaredKeyIndex? _keyIndex;

    /// <summary>
    /// A sparse index declared (<see cref="DeclareKeyIndex"/>): the key of each granule's first row and the last row's, the
    /// rows of the granules of one value, and the same keys unpadded when the caller gave them.
    /// </summary>
    private sealed record DeclaredKeyIndex(
        int Components, IReadOnlyList<byte[]> Keys, byte[] LastKey, long PureRows, (IReadOnlyList<byte[]> Keys, byte[] LastKey)? Unpadded);

    // The values each component of the key that is a function of a column takes in each granule, which the caller declared,
    // each its place in the key, its region's bytes and the rows of its granules of one value; written at completion.
    private IReadOnlyList<(int Component, byte[] Region, long SingleRows)>? _keyRuns;

    /// <summary>
    /// Declares the values each component of the file's key that is a function of a column takes in each granule
    /// (<see cref="GranuleKeyRuns"/>), which completion writes and names in the table of contents beside the key's sparse
    /// index: the caller, which writes its rows in the key's order, counts them as they come.
    /// </summary>
    /// <exception cref="InvalidOperationException">The writer carries no table of contents, or cuts no granules.</exception>
    internal void DeclareKeyRuns(IReadOnlyList<(int Component, byte[] Region, long SingleRows)> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (!_carriesContents || _indexes is null || _blockRows <= 0)
        {
            throw new InvalidOperationException("A key's values by granule ride in the file's table of contents, over granules, which this writer does not write.");
        }

        _keyRuns = runs;
    }

    /// <summary>
    /// The rows of the file's granules that hold one value of its key's indexed prefix (<see cref="ObjectContents.PureGranuleRows"/>),
    /// which the caller declared with its sparse index; -1 when it declared none.
    /// </summary>
    private long PureGranuleRows() => _keyIndex is { } declared ? declared.PureRows : -1;

    /// <summary>
    /// Declares the sparse index of the file's key (<see cref="GranuleKeys"/>): the key of the first row of each granule of
    /// <see cref="BlockRows"/> rows, row-encoded over <paramref name="components"/> components, and the last row's, which
    /// completion builds the index of, writes and names in the table of contents; and the rows of the granules that hold one
    /// value of the components, <paramref name="pureRows"/> (<see cref="ObjectContents.PureGranuleRows"/>). The caller, which
    /// writes its rows in the key's order, knows them; the keys are the writer's until it completes. With
    /// <paramref name="unpadded"/>, the same keys with their texts unpadded (<see cref="KeyCoding.UnpaddedTexts"/>): the index
    /// is written in the coding that takes fewer bytes, the row encoding's when they tie.
    /// </summary>
    /// <exception cref="InvalidOperationException">The writer carries no table of contents, or cuts no granules.</exception>
    internal void DeclareKeyIndex(
        int components, IReadOnlyList<byte[]> keys, byte[] lastKey, long pureRows, (IReadOnlyList<byte[]> Keys, byte[] LastKey)? unpadded = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(lastKey);
        if (!_carriesContents || _indexes is null || _blockRows <= 0)
        {
            throw new InvalidOperationException("A file's key index rides in its table of contents, over granules, which this writer does not write.");
        }

        _keyIndex = new DeclaredKeyIndex(components, keys, lastKey, pureRows, _unpaddedKeyIndex ? unpadded : null);
    }

    /// <summary>
    /// Declares the path directory of the top-level variant column <paramref name="column"/> before the file completes,
    /// as <see cref="VortexWriteOptions.VariantDirectories"/> does before its first row: a caller that counts the paths as
    /// it writes the rows, and the groups of rows they fall in, declares it once the last is written.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="column"/> is no top-level variant column of the file.</exception>
    internal void DeclareDirectory(string column, VariantDirectory directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        int field = _isTabular ? _schema.IndexOfField(column) : -1;
        if (field < 0 || _schema.GetField(field).Kind != DTypeKind.Variant)
        {
            throw new ArgumentException($"'{column}' is no top-level variant column of the file, and only those have a path directory.", nameof(column));
        }

        (_directories ??= new VariantDirectory?[_fieldCount])[field] = directory;
    }

    /// <summary>Where every column's chunks lie and the encodings their trees name, as the layout will say.</summary>
    private SliceChunks ChunkDirectory()
    {
        ChunkSpan[][] columns = new ChunkSpan[_fieldCount][];
        for (int field = 0; field < _fieldCount; field++)
        {
            AppendList<int> segments = _columnSegments[field];
            AppendList<long> chunkRows = _gathering?[field]?.ChunkRows ?? _chunkRows;
            ChunkSpan[] spans = new ChunkSpan[segments.Count];
            long row = 0;
            for (int chunk = 0; chunk < spans.Length; chunk++)
            {
                SegmentSpec spec = Segments[segments[chunk]];
                spans[chunk] = new ChunkSpan(spec.Offset, spec.Length, spec.AlignmentExponent, row, chunkRows[chunk], chunk);
                row += chunkRows[chunk];
            }

            columns[field] = spans;
        }

        // The encodings the chunks name are a prefix of the table, which only grows: the zone maps
        // written after may add some.
        return new SliceChunks([.. _arrayEncodings.Ids], columns);
    }

    /// <summary>What every blob of the file is assembled in, created with the first one.</summary>
    private ArrayBlobWriter.Workspace? _blobs;

    private WriteProbes? _probes;

    /// <summary>
    /// What a test watches the writer's chooser with, set before the first write: the writer hands it to each workspace it
    /// compresses in, and compresses its chunks on its own flow while one is set. None in production.
    /// </summary>
    internal WriteProbes? Probes
    {
        get => _probes;
        set
        {
            _probes = value;
            if (_blobs is not null)
            {
                _blobs.Probes = value;
            }
        }
    }

    /// <summary>The threads the writer spreads its work over: the columns' ingest, a column's zstd frames.</summary>
    private int _lanes = 1;

    /// <summary>The session's lanes its helpers compute on, shared with every writer of the session; null outside one.</summary>
    private LaneBudget _budget = LaneBudget.Process;

    /// <summary>The lane of the session's each of the caller's calls computes on, past the copy of its rows into the builder.</summary>
    private HeldCalls Calls => _calls ??= new HeldCalls(_budget, _memory);

    private HeldCalls? _calls;

    /// <summary>
    /// The loops that run the writer's pieces and units beside its caller, made with the first work that uses them, and ended
    /// as the writer is disposed: as many as its degree less its caller's lane, on the session's lanes, or the process's for
    /// a writer made without one.
    /// </summary>
    private LaneCrew? _crew;

    /// <summary>The lanes above one, rented with the first piece of work that uses them.</summary>
    private CrewPiece? _fan;

    // What the completed file holds by kind, as its report says it (BuildReport). Five numbers, as the report's six are with
    // their total, which is their sum: a writer's object grows by none, and its allocations are held to the byte.
    private (long Data, long Statistics, long ZoneMaps, long Indexes, long Footer) _writtenBytes;

    /// <summary>The sink position the write meter has counted to; an append starts it at the file's length.</summary>
    private long _meteredBytes;

    /// <summary>The write's activity, or null when nothing listens.</summary>
    private System.Diagnostics.Activity? _activity;

    private VortexFileWriter(
        VortexSession session, WriterMemory memory, ISegmentSink sink, DType schema, bool compress, VortexEdition target, int rowBlock,
        long blockBytes, bool fileStatistics, WritePolicy indexes, int indexBudgetPerMille, IKeyEncoder? keyEncoder,
        int stringBoundBytes, Guid? identity, string? scratchDirectory, long scratchMemoryBytes, long wideRowsAbove,
        FenceShape fences, bool elementStatistics, IReadOnlyDictionary<string, EncodingHint>? hints, bool budgetSparesRequired,
        bool sealScratch = false, bool carriesContents = false,
        IReadOnlyList<(int Field, string Key, Types.Variants.PathClass Class)>? variantKeys = null,
        Func<string, IHashTap?>? hashTaps = null, long hashedUnitBytes = 0)
    {
        VortexRuntimeChecks.Require();
        Session = session;
        _memory = memory;
        _sink = sink;
        _meteredBytes = sink.Position;
        _activity = VortexTelemetry.StartWrite();
        _elementStatistics = elementStatistics;
        _schema = schema;
        _identity = identity;
        _compress = compress;
        _fileStatistics = fileStatistics;
        _target = target;
        _rowBlock = rowBlock;
        _blockBytes = blockBytes;
        _mayShareChildren = ChunkCompactor.MayShareChildren(schema);
        _fixedWidth = FixedWidth(schema);
        _arrayEncodings = new EncodingDictionary(ComponentKind.Array, target);
        _layoutEncodings = new EncodingDictionary(ComponentKind.Layout, target);
        _isTabular = schema.Kind == DTypeKind.Struct;
        _rootValidity = _isTabular && schema.IsNullable ? new RootValidity(Account) : null;
        _blockRows = rowBlock;

        // A non-struct root is one column whose layout IS the root, with no struct level above it.
        _fieldCount = _isTabular ? schema.FieldCount : 1;
        _columnSegments = new AppendList<int>[Math.Max(_fieldCount, 1)];
        _written = new AppendList<string>[Math.Max(_fieldCount, 1)];
        _columns = new ColumnWriter[Math.Max(_fieldCount, 1)];
        _fieldNodes = new int[Math.Max(_fieldCount, 1)];
        for (int i = 0; i < _columnSegments.Length; i++)
        {
            _columnSegments[i] = new AppendList<int>();
            _written[i] = new AppendList<string>();
            // The distinct table has a consumer only if the edition can write a dictionary.
            _columns[i] = new ColumnWriter
            {
                EditionAllowsDictionary = ColumnCompressor.Allows(target, "vortex.dict"),
                StringBoundBytes = HasStringBounds(schema, _isTabular, i) ? stringBoundBytes : 0,
            };
        }

        if (hints is not null)
        {
            Pin(hints);
        }

        _indexes = IndexWriter.Asks(indexes) || carriesContents
            ? new IndexWriter(
                Account, indexes, schema, _isTabular, _fieldCount, indexBudgetPerMille, _blockRows, keyEncoder,
                scratchDirectory, scratchMemoryBytes, wideRowsAbove, sealScratch, variantKeys, hashTaps, hashedUnitBytes)
            {
                Fences = fences,
                BudgetSparesRequired = budgetSparesRequired,
            }
            : null;
    }

    /// <summary>
    /// Whether column <paramref name="field"/> is one whose zone map carries string bounds: a utf8 or
    /// binary column, and no other, so that no other column keeps any.
    /// </summary>
    private static bool HasStringBounds(DType schema, bool tabular, int field)
    {
        if (tabular && field >= schema.FieldCount)
        {
            return false;
        }

        return (tabular ? schema.GetField(field) : schema).Kind is DTypeKind.Utf8 or DTypeKind.Binary;
    }

    /// <summary>
    /// The row count a caller should batch in multiples of: such a batch, holding a chunk --
    /// <see cref="VortexWriteOptions.DataBlockTargetBytes"/> bytes, or when the writer sizes the
    /// chunks <see cref="AutomaticColumnBytes"/> of its widest column -- is written where it lies
    /// and pays no transit copy. Any other batch waits in transit for the rows completing its chunk.
    /// </summary>
    internal int PreferredBatchRows => _rowBlock > 0 ? _rowBlock : 1;

    /// <summary>
    /// Whether any batch has waited in the transit arena or with the small batches, which is what
    /// <see cref="PreferredBatchRows"/> exists to avoid.
    /// </summary>
    internal bool Buffered => _transit is not null || _staging is not null || _flying is not null || _line?.Flying == true;

    /// <summary>How many nodes wait in transit for their chunk.</summary>
    /// <remarks>Nothing in the library asks; the count exists for the tests of the small batches.</remarks>
    internal int HeldNodes => _pending.Count;

    /// <summary>
    /// Pins the scheme of every column the caller named, before the first batch, since the ingest
    /// state a scheme reads starts with it.
    /// </summary>
    private void Pin(IReadOnlyDictionary<string, EncodingHint> hints)
    {
        foreach ((string path, EncodingHint hint) in hints)
        {
            if (hint == EncodingHint.Auto)
            {
                continue;
            }

            if (!TryDescend(path, out ColumnWriter? column))
            {
                throw new ArgumentException(
                    $"The encoding hint '{path}' names no column of this schema.", nameof(hints));
            }

            column!.Pin(hint switch
            {
                EncodingHint.Canonical => ColumnScheme.None,
                EncodingHint.RunEnd => ColumnScheme.RunEnd,
                EncodingHint.Dictionary => ColumnScheme.Dict,
                EncodingHint.BitPacked => ColumnScheme.BitPacked,
                EncodingHint.Fsst => ColumnScheme.Fsst,
                EncodingHint.Alp => ColumnScheme.Alp,
                EncodingHint.Sequence => ColumnScheme.Sequence,
                EncodingHint.Zstd => ColumnScheme.Zstd,
                EncodingHint.AlpRd => ColumnScheme.AlpRd,
                EncodingHint.DecimalByteParts => ColumnScheme.DecimalByteParts,
                EncodingHint.Constant => ColumnScheme.Constant,
                EncodingHint.DateTimeParts => ColumnScheme.DateTimeParts,
                EncodingHint.Sparse => ColumnScheme.Sparse,
                EncodingHint.OnPair => ColumnScheme.OnPair,
                EncodingHint.Pco => ColumnScheme.Pco,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(hints), hint, "not a defined encoding hint"),
            });
        }
    }

    /// <summary>
    /// The column state a path names, creating the nodes under it: a top-level column, a
    /// <c>.</c>-separated path through structs and the extensions around them, or the empty path
    /// for the one column of a file whose root is not a struct.
    /// </summary>
    private bool TryDescend(string path, out ColumnWriter? column)
    {
        column = null;
        if (!_isTabular)
        {
            if (path.Length > 0)
            {
                return false;
            }

            column = _columns[0];
            return true;
        }

        // A top-level name that holds a dot is that column, as the scan reads it.
        int top = _schema.IndexOfField(path);
        if (top >= 0)
        {
            column = ToValues(_columns[top], _schema.GetField(top));
            return true;
        }

        string[] names = path.Split('.');
        int first = _schema.IndexOfField(names[0]);
        if (first < 0)
        {
            return false;
        }

        ColumnWriter writer = _columns[first];
        DType dtype = _schema.GetField(first);
        for (int i = 1; i < names.Length; i++)
        {
            // An extension is a node of its own in the tree, with the storage as its only child.
            while (dtype.Kind == DTypeKind.Extension)
            {
                writer = writer.Descend(0, 1);
                dtype = dtype.StorageType;
            }

            if (dtype.Kind != DTypeKind.Struct)
            {
                return false;
            }

            int field = dtype.IndexOfField(names[i]);
            if (field < 0)
            {
                return false;
            }

            writer = writer.Descend(field, dtype.FieldCount);
            dtype = dtype.GetField(field);
        }

        column = ToValues(writer, dtype);
        return true;
    }

    /// <summary>
    /// The node that holds a column's values, which is the one a scheme is chosen for: an
    /// extension's storage and a list's elements, each its node's only child. A pin left on the
    /// extension or the list itself would never be read, since no chooser runs there.
    /// </summary>
    private static ColumnWriter ToValues(ColumnWriter writer, DType dtype)
    {
        while (true)
        {
            switch (dtype.Kind)
            {
                case DTypeKind.Extension:
                    writer = writer.Descend(0, 1);
                    dtype = dtype.StorageType;
                    continue;
                case DTypeKind.List or DTypeKind.FixedSizeList:
                    writer = writer.Descend(0, 1);
                    dtype = dtype.ElementType;
                    continue;
                default:
                    return writer;
            }
        }
    }

    /// <summary>Starts a file over <paramref name="sink"/>.</summary>
    /// <param name="sink">Where the bytes go.</param>
    /// <param name="schema">The file's dtype. A struct makes it tabular; anything else is one column.</param>
    /// <returns>The writer. The caller completes and disposes it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sink"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="schema"/> has not been set.</exception>
    internal static VortexFileWriter Create(ISegmentSink sink, DType schema) =>
        Create(sink, schema, VortexWriteOptions.Default);

    /// <summary>Starts a file over <paramref name="sink"/> with explicit options.</summary>
    /// <param name="sink">Where the bytes go.</param>
    /// <param name="schema">The file's dtype.</param>
    /// <param name="options">Write-time policy.</param>
    /// <param name="session">The session whose registered extensions the schema may name beyond the target edition; none when null.</param>
    /// <param name="memory">The writer's memory, made already for the pipe it writes through or the job it writes for; one of its own when null.</param>
    /// <returns>The writer. The caller completes and disposes it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sink"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="schema"/> has not been set.</exception>
    internal static VortexFileWriter Create(ISegmentSink sink, DType schema, VortexWriteOptions options, VortexSession? session = null, WriterMemory? memory = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        Validate(schema, options, session?.Options.Extensions);

        int rowBlock = options.RowBlockSize ?? 0;
        if (rowBlock < 0)
        {
            throw new ArgumentException(
                "RowBlockSize must be positive, or null for one chunk per WriteAsync.",
                nameof(options));
        }

        long blockBytes = options.DataBlockTargetBytes ?? 0;
        if (blockBytes < 0)
        {
            throw new ArgumentException(
                "DataBlockTargetBytes must be positive, or null to disable byte coalescing.",
                nameof(options));
        }

        ArgumentNullException.ThrowIfNull(options.WritePolicy, nameof(options));
        WritePolicy indexes = options.Profile == WriteProfile.Fastest ? WritePolicy.None : options.WritePolicy;
        ArgumentOutOfRangeException.ThrowIfNegative(options.IndexBudgetPerMille, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegative(options.StringBoundBytes, nameof(options));
        VortexSession owner = session ?? VortexSession.Default;

        // Beneath an absent row of a nullable root, each column holds some value of a row that is not there: statistics
        // and zone maps of those values would answer for it, so the columns of such a root carry none, as the reference's
        // do (vortex-layout-0.93.0/src/layouts/file_stats.rs:814, zoned/writer.rs:127).
        bool rootNullable = schema.Kind == DTypeKind.Struct && schema.IsNullable;
        VortexFileWriter writer = new VortexFileWriter(
            owner, memory ?? new WriterMemory(owner), sink, schema, options.Compress, options.TargetEdition, rowBlock, blockBytes,
            options.FileStatistics && !rootNullable, indexes, options.IndexBudgetPerMille, options.KeyEncoder,
            options.StringBoundBytes, options.Identity, options.ScratchDirectory, options.ScratchMemoryBytes,
            options.WideRowsAbove, options.Fences, options.ElementStatistics, options.EncodingHints, options.BudgetSparesRequired,
            options.SealScratch,
            options.CarriesContents || options.ColumnSheetBytes is not null || options.ShreddedVariants is { Count: > 0 } || options.VariantDirectories is { Count: > 0 },
            IndexWriter.Asks(indexes) || options.Granulated ? IndexedKeys(schema, options.ShreddedVariants) : null,
            options.HashTaps, options.HashedUnitBytes)
        {
            _sizeFirst = options.Compression == CompressionProfile.Smallest,
            _zstdLevel = options.ZstdLevel,
            _metadata = UserMetadata.Ordered(options.Metadata),
            _automaticChunks = options.AutomaticChunks,
            _lanes = (session?.Lanes ?? LaneBudget.Process).DegreeOf(options.DegreeOfParallelism),
            _budget = session?.Lanes ?? LaneBudget.Process,
            _located = options.Located,
            _zones = options.Zones && !rootNullable,
            _zoneMapsOfOneZone = options.ZoneMapsOfOneZone,
            _marksOfOneGranule = options.MarksOfOneGranule,
            _contentsInFile = options.ContentsInFile,
            _unpaddedKeyIndex = options.UnpaddedKeyIndex,
        };
        writer._leastChunkBlocks = LeastChunkBlocks(options.RowBound, schema, writer._rowBlock);
        if (options.CarriesContents)
        {
            writer._carriesContents = true;
            writer._classUnits = new long[writer._fieldCount * ChunkClasses.Count];
            writer._wholeBytes = new long[writer._fieldCount];
            writer._geometry = new List<ChunkGeometry>[writer._fieldCount];
            for (int field = 0; field < writer._fieldCount; field++)
            {
                writer._geometry[field] = [];
            }
        }

        if (writer._indexes is { } built)
        {
            built.Spared = options.BudgetSpares;
            built.ExpectedRows = options.RowBound;
            built.BucketBits = options.HashedBucketBits;
            built.Streamer = writer.StreamPayloadsAsync;
            built.Lanes = writer._lanes > 1 ? writer._budget : null;
            built.KeyLanes = writer._lanes;
        }

        foreach (KeyValuePair<string, int> level in options.ZstdLevels)
        {
            (writer._zstdLevels ??= new int[writer._fieldCount])[schema.IndexOfField(level.Key)] = level.Value;
        }

        // The entries rather than Keys, whose enumerator is an allocated iterator.
        foreach (KeyValuePair<string, int> target in options.ColumnChunkTargetBytes)
        {
            (writer._gathering ??= new Gathering?[writer._fieldCount])[schema.IndexOfField(target.Key)] = new Gathering(target.Value);
        }

        // Every other top-level column gathers to the encoded bytes asked for, when they are.
        if (options.GatheredChunkBytes > 0 && writer._isTabular)
        {
            Gathering?[] gathering = writer._gathering ??= new Gathering?[writer._fieldCount];
            for (int field = 0; field < writer._fieldCount; field++)
            {
                gathering[field] ??= Gathering.Encoded(options.GatheredChunkBytes);
            }

            writer._gatheredBytes = options.GatheredChunkBytes;
            writer._gatheredCeiling = options.GatheredBytesCeiling;
        }

        writer._groupRows = writer._gathering is null ? 0 : options.GatheredGroupRows;
        writer._stagedRows = options.StagedRows;

        // A table of several columns cut into chunks by their bytes takes its caller's rows a block at a time, whatever its
        // degree, and sends them through its line, four at once: its blocks go as a merge's do, a merge saying itself how
        // many at once (FlightDepth). Its chunks are cut block by block, as a merge's are.
        if (writer._stagedRows == 0 && rowBlock > 0 && rowBlock < 2 * CensusSliceRows && options.AutomaticChunks && writer._isTabular
            && writer._fieldCount > 1)
        {
            writer._stagedRows = rowBlock;
            writer._blocksExactly = true;
            writer.FlightDepth = FlightsAhead;
        }

        // A sheet of each column a sheet describes, fed as the column's indexes are.
        if (options.ColumnSheetBytes is not null && writer._isTabular)
        {
            writer._indexes?.AddSheets(schema);
            writer._sheetBytes = options.ColumnSheetBytes;

            // And the counts of each column a sheet numbers the values of, over the whole object, bounded by its rows when
            // the caller knows them.
            if (options.Counted && CountsPlan.For(schema) is { } plan)
            {
                plan.RowBound = options.RowBound;
                writer._indexes?.AddCounts(plan);

                // And each column's statistics over the granules, and where each value lies, granule by granule.
                if (options.Granulated && writer._indexes is { } granulated)
                {
                    granulated.AddGranuleStats(schema);
                    granulated.AddLocates(schema);
                }
            }
        }

        writer._chunkPageEntries = Math.Max(options.ChunkPageEntries, 1);

        foreach (KeyValuePair<string, VariantDirectory> column in options.VariantDirectories ?? ImmutableDictionary<string, VariantDirectory>.Empty)
        {
            int field = writer._isTabular ? schema.IndexOfField(column.Key) : -1;
            if (field < 0 || schema.GetField(field).Kind != DTypeKind.Variant)
            {
                throw new ArgumentException($"'{column.Key}' is no top-level variant column of the file, and only those have a path directory.", nameof(options));
            }

            (writer._directories ??= new VariantDirectory?[writer._fieldCount])[field] = column.Value;
        }

        // The paths the writer counts itself, of each variant column whose directory nobody declared, a group a block.
        if (options.CountsPaths && writer._isTabular)
        {
            for (int field = 0; field < writer._fieldCount; field++)
            {
                if (schema.GetField(field).Kind == DTypeKind.Variant && writer._directories?[field] is null)
                {
                    (writer._census ??= new PathCensus?[writer._fieldCount])[field] = new PathCensus(options.StringBoundBytes, writer.CensusGroupRows) { Account = writer.Account };
                }
            }
        }

        // The paths of the list columns the options declare, by emitter, each built as the rows are taken.
        if (options.PathCounts is { Count: > 0 } declared && writer._isTabular)
        {
            List<PathCountsBuilder> builders = [];
            foreach (PathCountsPlan plan in declared)
            {
                if (PathCountsBuilder.For(plan, schema, writer.Account) is { } builder)
                {
                    builders.Add(builder);
                }
            }

            writer._paths = builders.Count > 0 ? [.. builders] : null;
        }

        foreach (KeyValuePair<string, VariantShredding> column in options.ShreddedVariants ?? ImmutableDictionary<string, VariantShredding>.Empty)
        {
            int field = writer._isTabular ? schema.IndexOfField(column.Key) : -1;
            if (field < 0 || schema.GetField(field).Kind != DTypeKind.Variant)
            {
                throw new ArgumentException($"'{column.Key}' is no top-level variant column of the file, and only those are shredded.", nameof(options));
            }

            (writer._shredding ??= new VariantShredding?[writer._fieldCount])[field] = column.Value;
            if (ChunkBlockBounds.Counted(column.Value) is { Length: > 0 } counted)
            {
                (writer._countedKeys ??= new (int, string, Types.Variants.PathClass)[]?[writer._fieldCount])[field] = counted;
                writer._chunkBounds ??= new ChunkBlockBounds?[writer._fieldCount];
                writer._variantTextBound = options.StringBoundBytes;
            }

            if (column.Value.Kind == VariantShreddingKind.Object)
            {
                string[] keys = new string[column.Value.Keys.Count];
                for (int key = 0; key < keys.Length; key++)
                {
                    keys[key] = column.Value.Keys[key].Name;
                }

                (writer._pathMaps ??= new VariantPathMap.Builder?[writer._fieldCount])[field] = new VariantPathMap.Builder(keys);
            }
        }

        return writer;
    }

    /// <summary>
    /// Refuses what a file whose root is a nullable struct cannot hold: an index, whose values beneath an absent row would
    /// answer for a row that is absent, and what a dataset's object carries, whose rows are records and never absent.
    /// </summary>
    /// <exception cref="ArgumentException">The options ask for one of them.</exception>
    private static void RequireNullableRootOptions(VortexWriteOptions options)
    {
        if (IndexWriter.Asks(options.WritePolicy))
        {
            throw new ArgumentException(
                "The schema's root is a nullable struct, whose columns hold no index: their values beneath an absent row " +
                "would answer for a row that is not there.",
                nameof(options));
        }

        if (options.CarriesContents || options.ColumnSheetBytes is not null || options.ShreddedVariants is { Count: > 0 }
            || options.VariantDirectories is { Count: > 0 } || options.Granulated || options.CountsPaths)
        {
            throw new ArgumentException(
                "The schema's root is a nullable struct, and a dataset's object is a struct of records, never absent.",
                nameof(options));
        }
    }

    /// <summary>
    /// Refuses options that cannot describe a file of <paramref name="schema"/>, before anything is
    /// opened or written: a component the target edition lacks, a hint or an index naming no
    /// column, metadata the postscript cannot carry.
    /// </summary>
    internal static void Validate(DType schema, VortexWriteOptions options, VortexExtensionRegistry? extensions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (schema.IsDefault)
        {
            throw new ArgumentException("The schema has not been set.", nameof(schema));
        }

        RequireSchemaInTarget(schema, options.TargetEdition, extensions);
        bool tabular = schema.Kind == DTypeKind.Struct;
        if (tabular && schema.IsNullable)
        {
            RequireNullableRootOptions(options);
        }

        // The entries rather than Keys, whose enumerator is an allocated iterator.
        foreach (KeyValuePair<string, EncodingHint> hint in options.Hints)
        {
            if (!Names(schema, tabular, hint.Key))
            {
                throw new ArgumentException($"The encoding hint '{hint.Key}' names no column of the schema {schema}.", nameof(options));
            }
        }

        foreach (string path in options.Indexes.Paths)
        {
            if (!Names(schema, tabular, path))
            {
                throw new ArgumentException($"The index policy names '{path}', which is no column of the schema {schema}.", nameof(options));
            }
        }

        foreach (KeyValuePair<string, int> target in options.ColumnChunkTargetBytes)
        {
            if (!tabular || schema.IndexOfField(target.Key) < 0)
            {
                throw new ArgumentException($"The chunk target '{target.Key}' names no top-level column of the schema {schema}.", nameof(options));
            }

            if (target.Value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), target.Value, $"The chunk target of '{target.Key}' must be positive.");
            }
        }

        foreach (KeyValuePair<string, int> level in options.ZstdLevels)
        {
            if (!tabular || schema.IndexOfField(level.Key) < 0)
            {
                throw new ArgumentException($"The zstd level '{level.Key}' names no top-level column of the schema {schema}.", nameof(options));
            }

            if (level.Value < ManagedCompressions.Zstd.ZstdCompressor.MinLevel || level.Value > ManagedCompressions.Zstd.ZstdCompressor.MaxLevel)
            {
                throw new ArgumentOutOfRangeException(nameof(options), level.Value, $"The zstd level of '{level.Key}' is out of zstd's range.");
            }
        }

        UserMetadata.Validate(options.Metadata);
    }

    /// <summary>Whether <paramref name="path"/> is a column: a top-level name, a dotted path through structs, or the empty path of a file whose root is not a struct.</summary>
    internal static bool Names(DType schema, bool tabular, string path) =>
        tabular ? IndexWriter.TryResolve(schema, tabular, path, out _, out _, out _) : path.Length == 0;

    /// <summary>
    /// Rejects a schema naming an extension dtype the target edition does not carry, unless the
    /// writer's session registers it: a registered extension lies outside every edition by design,
    /// and a reader needs the same registration to read it as more than its storage.
    /// </summary>
    private static void RequireSchemaInTarget(DType dtype, VortexEdition target, VortexExtensionRegistry? extensions)
    {
        if (dtype.Kind == DTypeKind.Extension)
        {
            string id = dtype.ExtensionId;
            if (!EditionRegistry.Contains(target, ComponentKind.DType, id) && extensions?.IsRegistered(dtype.ExtensionIdUtf8) != true)
            {
                VortexEdition? introduced = EditionRegistry.IntroducedIn(ComponentKind.DType, id);
                throw new VortexUnsupportedException(
                    id,
                    VortexComponentKind.DType,
                    introduced is null
                        ? "No core edition contains it, so no target can emit it."
                        : $"The write targets edition {EditionRegistry.Name(target)}, which does not " +
                          $"contain it; it was introduced in {EditionRegistry.Name(introduced.Value)}.");
            }
        }

        for (int i = 0; i < dtype.FieldCount; i++)
        {
            RequireSchemaInTarget(dtype.GetField(i), target, extensions);
        }

        if (dtype.Kind is DTypeKind.List or DTypeKind.FixedSizeList)
        {
            RequireSchemaInTarget(dtype.ElementType, target, extensions);
        }
        else if (dtype.Kind == DTypeKind.Extension)
        {
            RequireSchemaInTarget(dtype.StorageType, target, extensions);
        }
    }

    /// <summary>Creates a file at <paramref name="path"/>.</summary>
    /// <param name="path">The destination path; a file there is replaced once this one completes.</param>
    /// <param name="schema">The file's dtype.</param>
    /// <returns>The writer, which owns the underlying stream.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    internal static VortexFileWriter Create(string path, DType schema) =>
        Create(path, schema, VortexWriteOptions.Default);

    /// <summary>Creates a file at <paramref name="path"/> with explicit options.</summary>
    /// <param name="path">The destination path; a file there is replaced once this one completes.</param>
    /// <param name="schema">The file's dtype.</param>
    /// <param name="options">Write-time policy.</param>
    /// <returns>The writer, which owns the underlying stream.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    internal static VortexFileWriter Create(string path, DType schema, VortexWriteOptions options) =>
        Create(path, schema, options, VortexSession.Default);

    /// <summary>A writer at <paramref name="path"/>, in <paramref name="session"/>: a pipe over the file's handle, whose flush is the only I/O.</summary>
    /// <remarks>The options are checked before the file is opened, so a refused writer leaves whatever was at the path.</remarks>
    /// <param name="path">The destination path; a file there is replaced once this one completes.</param>
    /// <param name="schema">The file's dtype.</param>
    /// <param name="options">Write-time policy.</param>
    /// <param name="session">The session the writer belongs to.</param>
    /// <param name="given">The writer's memory, given back with it; one of its own when null.</param>
    internal static VortexFileWriter Create(string path, DType schema, VortexWriteOptions options, VortexSession session, WriterMemory? given = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        Validate(schema, options, session.Options.Extensions);
        options = Identified(options, session);

        // One memory for the writer and the pipe it writes through, whose segments are the writer's bytes in flight.
        WriterMemory memory = given ?? new WriterMemory(session);
        FilePipeWriter pipe = FilePipeWriter.Create(path, new AccountMemoryPool(memory.Account), options.Durable);
        try
        {
            VortexFileWriter writer = Create(SinkOver(pipe, session, options, memory.Account), schema, options, session, memory);
            writer._filePipe = pipe;
            return writer;
        }
        catch
        {
            pipe.Abandon();
            memory.Dispose();
            throw;
        }
    }

    /// <summary>A writer over <paramref name="sink"/>, in <paramref name="session"/>; the writer completes the pipe.</summary>
    internal static VortexFileWriter Create(System.IO.Pipelines.PipeWriter sink, DType schema, VortexWriteOptions options, VortexSession session)
    {
        options = Identified(options, session);
        WriterMemory memory = new WriterMemory(session);
        VortexFileWriter writer = Create(SinkOver(sink, session, options, memory.Account), schema, options, session, memory);
        writer._callerPipe = sink;
        return writer;
    }

    /// <summary>
    /// The options of a file the session writes, its identity minted now when the file is sealed: a
    /// sealed file's object id is its identity, so that a dataset importing it can check the one its
    /// entry records against the one its envelope binds.
    /// </summary>
    private static VortexWriteOptions Identified(VortexWriteOptions options, VortexSession session) =>
        !session.Seals
            ? options
            : (options.Identity is null ? options.WithIdentity(Guid.NewGuid()) : options) with { SealScratch = true };

    /// <summary>
    /// The sink over <paramref name="pipe"/>: a sealing stage when the session seals its files, its frame counted for
    /// <paramref name="account"/>, the writer's; a plain one otherwise.
    /// </summary>
    private static ISegmentSink SinkOver(System.IO.Pipelines.PipeWriter pipe, VortexSession session, VortexWriteOptions options, MemoryAccount account)
    {
        if (!session.Seals)
        {
            return new PipeSegmentSink(pipe);
        }

        byte[] objectId = new byte[Sealing.SealedFormat.ObjectIdBytes];
        options.Identity!.Value.TryWriteBytes(objectId);
        Sealing.SealParameters parameters = Sealing.SealParameters.ForFile() with { ObjectId = objectId };
        return new Sealing.SealingSegmentSink(pipe, parameters, session.Keys!.FileKeyAsync) { Account = account };
    }

    /// <summary>The session the writer belongs to.</summary>
    internal VortexSession Session { get; }

    /// <summary>
    /// Hands the writer the put that takes what it writes to a store, which completing the file awaits,
    /// whose failure a flush that finds the pipe's reader gone throws, and which
    /// <paramref name="abandoned"/> cancels when the file is given up. The writer disposes it.
    /// </summary>
    internal void UploadTo(Task upload, CancellationTokenSource abandoned)
    {
        _upload = upload;
        _uploadAbandoned = abandoned;
        switch (_sink)
        {
            case PipeSegmentSink pipe:
                pipe.Upload = upload;
                break;
            case Sealing.SealingSegmentSink sealing:
                sealing.Upload = upload;
                break;
        }
    }

    /// <summary>The pipe over the file this writer opened, created or appended to; null over a caller's sink.</summary>
    internal FilePipeWriter? FilePipe => _filePipe;

    /// <summary>
    /// An append to <paramref name="path"/>, in <paramref name="session"/>: a sealed file is continued
    /// with an epoch of its own, under the data key it names, which the session's keyring unwraps.
    /// </summary>
    internal static async ValueTask<VortexFileWriter> AppendInSessionAsync(
        string path, VortexWriteOptions? options, VortexSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        return await AppendAsync(path, options, null, session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes the rows of node <paramref name="root"/> into the file: whole blocks are written where
    /// they lie when nothing is pending, anything else waits in the transit arena for the rows that
    /// complete its last block.
    /// </summary>
    /// <param name="arena">The arena holding the rows; the caller keeps it, and may reset it once this returns.</param>
    /// <param name="root">The rows' node. Its dtype must be the file's.</param>
    /// <param name="seal">
    /// Whether whole blocks go out now whatever their bytes: a flush, or the writer's own builder,
    /// whose buffers are only borrowed for the call.
    /// </param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <returns>A task that completes when the rows' segments are with the sink.</returns>
    private async ValueTask WriteCoreAsync(CanonicalArena arena, int root, bool seal, CancellationToken cancellationToken)
    {
        int rows = arena.GetNode(root).Length;
        if (rows == 0)
        {
            // An empty chunk is legal but pointless, and it would make the chunk lists of the
            // columns disagree with a reader's expectation of non-degenerate children.
            return;
        }

        RequireMatchingSchema(arena.GetNode(root).DType);
        await TakeAsync(arena, root, rows, seal, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><see cref="WriteCoreAsync"/> for <paramref name="rows"/> rows of the file's schema.</summary>
    private async ValueTask TakeAsync(CanonicalArena arena, int root, int rows, bool seal, CancellationToken cancellationToken)
    {
        // Rows delivered encoded are decoded here, once, so that the statistics, the distinct
        // tables, the indexes and the blob writer behind this line only ever meet canonical nodes.
        root = arena.DecodedTree(root);

        // Every call's rows reach the file in the order of the calls, whatever waits or flies after this line.
        TakeRootValidity(arena, root, 0, rows);

        // A batch that waits with the ones after it has its paths counted with them, as they go through together
        // (UnstageAsync): a compaction's merge hands its writer a run of a few rows at a time, each of which was counted on a
        // lane of its own.
        if (Stages(rows, seal))
        {
            await WriteCountedAsync(arena, root, rows, seal, cancellationToken).ConfigureAwait(false);
            return;
        }

        // A writer that takes its rows a block at a time cuts a call of a block or more into blocks, each counted as it goes.
        if (_blocksExactly && !seal)
        {
            await StartAsync(cancellationToken).ConfigureAwait(false);
            await WriteInBlocksAsync(arena, root, rows, cancellationToken).ConfigureAwait(false);
            return;
        }

        // The rows waiting go through first, counted first, the rows of each call following those of the call before.
        await UnstageAsync(cancellationToken).ConfigureAwait(false);
        long raised = await HoldRoomAsync(arena.NamedBytes(root), cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteWholeAsync(arena, root, rows, seal, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _memory.Close(raised);
        }
    }

    /// <summary>The rows of a call that goes through whole, none waiting before them.</summary>
    private async ValueTask WriteWholeAsync(CanonicalArena arena, int root, int rows, bool seal, CancellationToken cancellationToken)
    {
        // The paths of the variant columns counted on other lanes while the rows are taken, and done counting before the
        // caller may reset the arena.
        bool counting = _census is not null && CountPaths(arena, root, rows);
        try
        {
            await WriteCountedAsync(arena, root, rows, seal, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (counting)
            {
                await CountedPathsAsync(quietly: true).ConfigureAwait(false);
            }

            throw;
        }

        if (counting)
        {
            await CountedPathsAsync(quietly: false).ConfigureAwait(false);
        }
    }

    /// <summary>The rows of a group the paths the writer counts name: a block's, a granule's.</summary>
    private long CensusGroupRows => Math.Max(_blockRows, 1);

    /// <summary>The rows of a call counted on a lane of their own, at least, when the call's rows are cut in slices.</summary>
    private const int CensusSliceRows = 16_384;

    /// <summary>
    /// The calls whose rows the writer's census counted in slices. Internal and diagnostic: without it, a census counted on
    /// one lane is invisible to the tests.
    /// </summary>
    internal int CensusesSliced { get; private set; }

    /// <summary>
    /// Counts the paths of the rows of <paramref name="root"/> into each variant column's census, made ready here, which may
    /// add nodes to the arena: on one lane, here, at once; on more, in slices offered to the writer's crew, which its loops
    /// count while the writer takes the same rows, and which <see cref="CountedPathsAsync"/> waits for, counting itself those
    /// no loop took. The first slice counts into the census, each other into a census of its own merged into it in order
    /// (<see cref="PathCensus.Merge"/>): the census the rows counted in order make.
    /// </summary>
    /// <returns>Whether slices are offered, which <see cref="CountedPathsAsync"/> must then wait for.</returns>
    /// <remarks>
    /// One lane counting the rows of an append of 16 lanes left 109 to 117 ms of a 617 ms append unhidden: its rows cost
    /// some 190 ns each, the writer's own work at 16 lanes less.
    /// </remarks>
    private bool CountPaths(CanonicalArena arena, int root, int rows)
    {
        PathCensus?[] census = _census!;
        PathCensus.Counting[] ready = new PathCensus.Counting[census.Length];
        for (int field = 0; field < census.Length; field++)
        {
            if (census[field] is not null)
            {
                ready[field] = PathCensus.Prepare(arena, arena.GetNode(root).GetFieldIndex(field), rows);
            }
        }

        if (_lanes <= 1)
        {
            CountSlice(ready, 0, 0, rows);
            return false;
        }

        System.Diagnostics.Debug.Assert(_censusOffered == 0, "A census is counted while the one before is still offered.");
        int slices = Math.Max(1, Math.Min(_lanes, rows / CensusSliceRows));
        if (slices > 1)
        {
            CensusesSliced++;
            PathCensus?[][] sliced = _sliceCensus ??= new PathCensus?[census.Length][];
            for (int field = 0; field < census.Length; field++)
            {
                if (census[field] is null)
                {
                    continue;
                }

                PathCensus?[] kept = sliced[field] ??= [];
                if (kept.Length < slices)
                {
                    Array.Resize(ref kept, slices);
                    sliced[field] = kept;
                }

                for (int slice = 1; slice < slices; slice++)
                {
                    kept[slice] ??= new PathCensus(census[field]!.StringBoundBytes, CensusGroupRows) { Account = Account };
                }
            }
        }

        if (_censusSlices.Length < slices)
        {
            Array.Resize(ref _censusSlices, slices);
        }

        for (int slice = 0; slice < slices; slice++)
        {
            CensusSlice unit = _censusSlices[slice] ??= new CensusSlice(this);
            unit.Ready = ready;
            unit.At = slice;
            unit.Start = (int)((long)rows * slice / slices);
            unit.End = (int)((long)rows * (slice + 1) / slices);
            unit.Offer(Crew);
        }

        _censusOffered = slices;
        return true;
    }

    /// <summary>
    /// Waits for the slices <see cref="CountPaths"/> offered, counting here those no loop took, then merges them in order;
    /// <paramref name="quietly"/>, for a write that failed, without the merge and without throwing.
    /// </summary>
    private async ValueTask CountedPathsAsync(bool quietly)
    {
        int slices = _censusOffered;
        _censusOffered = 0;
        Exception? failed = null;
        for (int slice = 0; slice < slices; slice++)
        {
            try
            {
                await _censusSlices[slice]!.RunOrWaitAsync(Crew).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failed ??= error;
            }
        }

        for (int slice = 0; slice < slices; slice++)
        {
            _censusSlices[slice]!.Ready = [];
        }

        if (quietly)
        {
            return;
        }

        if (failed is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        }

        PathCensus?[] census = _census!;
        for (int field = 0; field < census.Length; field++)
        {
            for (int slice = 1; census[field] is { } own && slice < slices; slice++)
            {
                own.Merge(_sliceCensus![field]![slice]!);
            }
        }
    }

    /// <summary>
    /// Counts rows <c>[start, end)</c> of those made ready: slice <paramref name="at"/>, the first into each column's
    /// census, any other into its own census of the slice, cleared first.
    /// </summary>
    private void CountSlice(PathCensus.Counting[] ready, int at, int start, int end)
    {
        PathCensus?[] census = _census!;
        for (int field = 0; field < census.Length; field++)
        {
            if (census[field] is not { } own)
            {
                continue;
            }

            PathCensus into = at == 0 ? own : _sliceCensus![field]![at]!;
            if (at > 0)
            {
                into.Clear();
            }

            into.Add(in ready[field], start, end - start);
        }
    }

    /// <summary>The census's slices, kept from one call to the next, the first <see cref="_censusOffered"/> of them offered.</summary>
    private CensusSlice?[] _censusSlices = [];

    /// <summary>The slices of the census offered and not yet waited for; 0 when none is.</summary>
    private int _censusOffered;

    /// <summary>A slice of a call's rows, counted into the census of its slice by a loop of the writer's crew, or by the writer.</summary>
    private sealed class CensusSlice(VortexFileWriter writer) : AheadUnit
    {
        internal PathCensus.Counting[] Ready = [];
        internal int At;
        internal int Start;
        internal int End;

        protected override void Execute() => writer.CountSlice(Ready, At, Start, End);
    }

    /// <summary>
    /// Takes a call of a block or more a block at a time, as a merge hands its writer its blocks: the rows staged before it
    /// completed to a block from the call's first rows, copied in; then each whole block of the call, lent where it lies in the
    /// caller's arena and assembled there, its records over the caller's buffers, by a loop of the writer's crew when it has
    /// lanes; and the rows past the last whole block staged for the next call. Every cut is made in the caller's arena before a
    /// block flies: the assemblies read it, and a slice made meanwhile would grow it under them. The call returns once every
    /// block landed and the chunks they ended were emitted, so that the caller may reset its arena.
    /// </summary>
    /// <remarks>
    /// Each whole block was copied as it was assembled, its texts compacted, then copied again by the emission of its chunk:
    /// 30 % of the write of a table of mixed columns, for the same bytes out (2026-12-06). Lent, a block is copied once, by the
    /// emission that reads it, and the call waits for those emissions rather than for the flights alone: the chunk a flight
    /// ends is emitted on its lanes after the flight lands, from the block's records.
    /// </remarks>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder))]
    private async ValueTask WriteInBlocksAsync(CanonicalArena arena, int root, int rows, CancellationToken cancellationToken)
    {
        int block = _stagedRows;
        int head = _staging is { Rows: > 0 } staged ? Math.Min(rows, block - staged.Rows) : 0;
        int whole = (rows - head) / block;
        int tail = rows - head - (whole * block);
        int headNode = head == 0 ? -1 : CanonicalSlice.SliceAcross(arena, arena, root, 0, head);
        int tailNode = tail == 0 ? -1 : CanonicalSlice.SliceAcross(arena, arena, root, rows - tail, tail);
        Block<int> blocks = whole == 0 ? default : Blocks.Rent<int>(whole);
        try
        {
            for (int b = 0; b < whole; b++)
            {
                blocks[b] = CanonicalSlice.SliceAcross(arena, arena, root, head + (b * block), block);
            }

            bool lent = false;
            try
            {
                if (headNode >= 0 && Stage(arena, headNode, head).Rows >= block)
                {
                    await FlyAsync(cancellationToken).ConfigureAwait(false);
                }

                for (int b = 0; b < whole; b++)
                {
                    Staging staging = StagingOf();
                    staging.Parts.Add(new StagedPart(arena, blocks[b], 0, block, -1));
                    staging.Lent = true;
                    lent = true;
                    staging.Rows = block;
                    staging.Bytes = arena.NamedBytes(blocks[b]);
                    Atomic.Add(ref _decodedBytes, staging.Bytes);
                    await FlyAsync(cancellationToken).ConfigureAwait(false);
                }

                if (tailNode >= 0)
                {
                    _ = Stage(arena, tailNode, tail);
                }

                await LandAsync().ConfigureAwait(false);

                // The chunks the lent blocks ended are emitted from the caller's buffers: compressed, though not written
                // before their place in the file, as the caller takes them back, unless the writer keeps the batch they lie
                // in; and the rows of them that wait for their chunk copied.
                if (lent)
                {
                    // Short of memory, the rows that wait for their chunk make a shorter one, where they would be copied.
                    if (_memory.Lacks(_pendingBytes + Atomic.Read(ref _gatheredHeld)))
                    {
                        await EndShortAsync(cancellationToken).ConfigureAwait(false);
                    }

                    if (_lent is null)
                    {
                        await EmissionsEndAsync().ConfigureAwait(false);
                    }

                    OwnBorrowed();
                }
            }
            catch
            {
                // The blocks that flew land and the chunks in emission end, whatever becomes of them, before the caller, failed,
                // may reset its arena; what waits, over its buffers or not, is let go. The call's rows went in part, and the
                // chunks in emission were let go with them: the writer gives its file up rather than complete it without them.
                await SettleAsync().ConfigureAwait(false);
                if (_transit is not null)
                {
                    ResetTransit();
                }

                _givenUp = true;
                throw;
            }
        }
        finally
        {
            Blocks.Return(blocks);
        }
    }

    /// <summary><see cref="WriteCoreAsync"/> for rows checked against the schema and decoded, their paths counted aside.</summary>
    private async ValueTask WriteCountedAsync(CanonicalArena arena, int root, int rows, bool seal, CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);

        // A small batch waits with the ones after it until together they make a batch worth the
        // work every batch costs below: its statistics, its chunk's sizing, its copy in transit,
        // and a node more to concatenate when its chunk goes out.
        if (Stages(rows, seal))
        {
            // A merge's writer sends a block exactly, the run that crosses it cut there: a block goes out where it lies, where
            // a batch a few rows past it left them in transit, and every batch after it was copied there whole behind them and
            // concatenated again to go out.
            if (_stagedRows > 0 && (_staging?.Rows ?? 0) + rows > _stagedRows)
            {
                int head = _stagedRows - (_staging?.Rows ?? 0);
                _ = Stage(arena, CanonicalSlice.SliceAcross(arena, arena, root, 0, head), head);
                await FlyAsync(cancellationToken).ConfigureAwait(false);
                root = CanonicalSlice.SliceAcross(arena, arena, root, head, rows - head);
                rows -= head;
            }

            Staging staging = Stage(arena, root, rows);
            if (_stagedRows > 0 && staging.Rows >= _stagedRows)
            {
                await FlyAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (_stagedRows == 0 && (staging.Rows >= StagedRows || staging.Bytes >= StagedBytes || CompletesABlock(staging)))
            {
                await UnstageAsync(cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        await UnstageAsync(cancellationToken).ConfigureAwait(false);

        // Rows that go out without waiting: what they weigh decoded, which the rows staged count as they are staged. Sized
        // once: the size walks every view of the rows' texts, and the write below asks it again.
        long named = arena.NamedBytes(root);
        Atomic.Add(ref _decodedBytes, named);
        await WriteDecodedAsync(arena, root, rows, seal, cancellationToken, named).ConfigureAwait(false);
    }

    /// <summary><see cref="WriteCoreAsync"/> for rows checked against the schema and decoded, which go out now or wait in transit.</summary>
    /// <remarks>
    /// A batch of a list of texts was sized twice, once for the bytes the writer counts and once for whether it goes out
    /// where it lies: each a walk of every view, 11 % of its write each (2026-12-06). The caller that sized it passes the
    /// bytes its rows name (<see cref="CanonicalArena.NamedBytes"/>) as <paramref name="named"/>, -1 otherwise.
    /// </remarks>
    private async ValueTask WriteDecodedAsync(CanonicalArena arena, int root, int rows, bool seal, CancellationToken cancellationToken, long named = -1)
    {
        if (_rowBlock == 0)
        {
            // One call, one chunk.
            await IngestAsync(arena, root).ConfigureAwait(false);
            await EmitChunkAsync(arena, root, rows, cancellationToken).ConfigureAwait(false);
            return;
        }

        // The writer's own builder hands its chunks over already cut, whole blocks with nothing in
        // transit, and those go out as they are, like any sealed batch.
        // Under columns that gather, rows written at once are taken a few blocks at a time, the widest column's bytes those a
        // gathered chunk aims at: a column cuts its chunks where the file's end, and a merge that hands over long runs would
        // leave chunks of a whole run, which a read of a few rows fetches whole.
        // A block at a time too, as a merge's writer and one that takes its rows a block at a time write them: a column of a
        // block of more than its chunk's bytes ends its chunk with the block, where blocks went into chunks of eight.
        long gathered = _gatheredBytes > 0 && rows >= _rowBlock ? GatheredChunkRows(arena, root, rows) : long.MaxValue;
        if ((_automaticChunks && !(seal && _pending.Count == 0 && rows % _rowBlock == 0)) || gathered < rows)
        {
            (long widest, long total) = _automaticChunks ? ColumnBytes(arena, root, named) : (0, 0);
            long chunk = _automaticChunks ? Math.Min(AutomaticChunkRows(widest, total, rows), gathered) : gathered;
            chunk = ChunkWithin(chunk, _pendingRows, rows);
            await WriteInChunksAsync(arena, root, rows, chunk, cancellationToken).ConfigureAwait(false);
            while (seal && _pendingRows >= _rowBlock)
            {
                await EmitBlockAsync(cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        // The statistics pass runs before any copy or emission: the decode that produced the batch
        // has just touched every byte, and a row's block does not depend on where the row ends up.
        await IngestAsync(arena, root).ConfigureAwait(false);

        // Nothing pending and already big enough: write it where it lies, with no transit copy.
        if (_pending.Count == 0 &&
            rows >= _rowBlock &&
            (seal || (named >= 0 ? named : arena.NamedBytes(root)) >= _blockBytes) &&
            rows % _rowBlock == 0)
        {
            await EmitChunkAsync(arena, root, rows, cancellationToken).ConfigureAwait(false);
            return;
        }

        Hold(arena, root, _borrowing);
        while (_pendingRows >= _rowBlock && (seal || _pendingBytes >= _blockBytes))
        {
            await EmitBlockAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ingests a chunk of the file taken whole and emits it. A writer whose columns all gather and whose ingest goes across
    /// its lanes gathers each column in the ingest's own pass, an item beside its accumulators (<see cref="GatherItem"/>),
    /// and the emission then has a pass of its own only for the columns whose chunk is due.
    /// </summary>
    /// <remarks>
    /// A merge's writer passed each block through two passes over its lanes, the second only to gather the columns, each
    /// waiting for its slowest item: of a consolidation's 0.9 ms a block on the one lane the blocks go through one after
    /// another, the gathering pass took 0.4 (2026-11-17).
    /// </remarks>
    private async ValueTask IngestThenEmitAsync(CanonicalArena arena, int node, int rows, CancellationToken cancellationToken)
    {
        _gatherInIngest = GathersInIngest(rows);
        _ingestGathered = false;

        // The column that writes early is chosen before the chunk's rows are gathered, wherever they are gathered: on one
        // lane, the emission gathers them after the choice (EmitChunkAsync).
        Over();
        try
        {
            await IngestAsync(arena, node).ConfigureAwait(false);
        }
        finally
        {
            _gatherInIngest = false;
        }

        // Gathered only when the ingest went across the lanes, which says so.
        _gatheredInIngest = _ingestGathered;
        try
        {
            await EmitChunkAsync(arena, node, rows, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gatheredInIngest = false;
        }
    }

    // Whether the ingest under way gathers the columns (an item each), whether it did, and whether the emission after it
    // finds them gathered.
    private bool _gatherInIngest;
    private bool _ingestGathered;
    private bool _gatheredInIngest;

    /// <summary>An item of an ingest across the lanes that gathers a column, its field in the low twenty bits.</summary>
    private const int GatherItem = 1 << 29;

    /// <summary>
    /// Whether a chunk of <paramref name="rows"/> rows gathers its columns in its ingest: every column gathers, the chunk's
    /// columns are compressed across the lanes, its ingest goes across them, and none would gather past int.MaxValue rows.
    /// </summary>
    private bool GathersInIngest(int rows)
    {
        if (_stagedRows == 0 || _gathering is not { } gathering || !CompressesAcross || Fan is null || _fieldCount <= 1
            || _blockRows == 0 || rows % _blockRows != 0 || GatheringOverflows(rows)
            || !(_indexes is null or { AsksNothing: true } || _indexes.FeedsAcross))
        {
            return false;
        }

        foreach (Gathering? column in gathering)
        {
            if (column is null)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Takes a batch into chunks of <paramref name="chunk"/> rows, cutting it where its chunks end before anything
    /// reads it: every chunk it holds whole is written where it lies, and the rest waits in transit
    /// for the rows that complete its chunk, which then goes out whole with nothing carried.
    /// </summary>
    /// <remarks>
    /// The cut comes first because the statistics pass feeds the distinct tables the chooser prices
    /// a chunk's dictionary from, and a table that saw rows of two chunks serves neither: the
    /// chooser would walk each column of each chunk again. A chunk's size follows from the batch's
    /// width -- its widest column and all of them, per row -- and the rows already in transit keep
    /// theirs until their chunk goes out.
    /// </remarks>
    private async ValueTask WriteInChunksAsync(CanonicalArena arena, int root, int rows, long chunk, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < rows)
        {
            if (_pendingRows >= chunk)
            {
                await EmitBlockAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            int left = rows - offset;
            if (_pendingRows == 0 && left >= chunk)
            {
                int whole = (int)chunk;
                int piece = whole == rows ? root : CanonicalSlice.SliceAcross(arena, arena, root, offset, whole);
                await IngestThenEmitAsync(arena, piece, whole, cancellationToken).ConfigureAwait(false);
                offset += whole;
                continue;
            }

            int take = (int)Math.Min(left, chunk - _pendingRows);
            int part = take == rows ? root : CanonicalSlice.SliceAcross(arena, arena, root, offset, take);
            await IngestAsync(arena, part).ConfigureAwait(false);
            Hold(arena, part, _borrowing);
            offset += take;
        }

        if (_pendingRows >= chunk)
        {
            await EmitBlockAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The rows a batch of <paramref name="rows"/> rows is taken in under columns that gather: whole blocks whose widest
    /// column's canonical bytes are those a gathered chunk aims at, a block at least.
    /// </summary>
    private long GatheredChunkRows(CanonicalArena arena, int root, int rows)
    {
        (long widest, _) = ColumnBytes(arena, root);
        long perBlock = Math.Max(1, widest * _rowBlock / rows);
        return Math.Max(1, _gatheredBytes / perBlock) * _rowBlock;
    }

    /// <summary>
    /// The rows of a chunk the writer sizes, for rows whose widest column holds
    /// <paramref name="widest"/> canonical bytes and whose columns hold <paramref name="total"/>
    /// over <paramref name="rows"/> rows: as many whole blocks as keep the widest column within
    /// <see cref="AutomaticColumnBytes"/> and all of them within <see cref="AutomaticChunkBytes"/>,
    /// one block at least and <see cref="AutomaticChunkMaxBlocks"/> at most.
    /// </summary>
    private long AutomaticChunkRows(long widest, long total, long rows)
    {
        long blocks = AutomaticChunkMaxBlocks;
        if (widest > 0)
        {
            blocks = Math.Min(blocks, AutomaticColumnBytes * rows / widest / _rowBlock);
        }

        if (total > 0)
        {
            blocks = Math.Min(blocks, AutomaticChunkBytes * rows / total / _rowBlock);
        }

        return Math.Max(Math.Max(1, blocks), _leastChunkBlocks) * _rowBlock;
    }

    /// <summary>
    /// The fewest blocks a chunk holds so that a file of <paramref name="rowBound"/> rows keeps its
    /// footer, a flat layout per chunk and leaf column, within half the tables a traversal may visit
    /// (<see cref="VortexLimits.MaxFlatBufferTables"/>): <c>2 × rows × columns / tables</c> rows,
    /// in whole blocks. Zero without a bound, or when one call is one chunk.
    /// </summary>
    internal static long LeastChunkBlocks(long rowBound, DType schema, int rowBlock)
    {
        if (rowBound <= 0 || rowBlock <= 0)
        {
            return 0;
        }

        long rows = (long)Math.Ceiling(2.0 * rowBound * LeafColumns(schema) / VortexLimits.MaxFlatBufferTables);
        return (rows + rowBlock - 1) / rowBlock;
    }

    /// <summary>The columns of <paramref name="dtype"/> a layout writes a flat layout for: each leaf of its structs.</summary>
    private static long LeafColumns(DType dtype)
    {
        if (dtype.Kind != DTypeKind.Struct)
        {
            return 1;
        }

        long leaves = 0;
        for (int i = 0; i < dtype.FieldCount; i++)
        {
            leaves += LeafColumns(dtype.GetField(i));
        }

        return Math.Max(leaves, 1);
    }

    /// <summary>
    /// The canonical bytes of the widest column of <paramref name="root"/>, and of all its columns:
    /// of a text column, the bytes its rows name, since a batch cut from a larger one keeps that
    /// one's whole heap and would otherwise be sized as holding it.
    /// </summary>
    /// <param name="arena">The arena holding the rows.</param>
    /// <param name="root">The rows' node.</param>
    /// <param name="named">The bytes the rows name when the caller sized them already; -1 when it did not.</param>
    private (long Widest, long Total) ColumnBytes(CanonicalArena arena, int root, long named = -1)
    {
        if (!_isTabular)
        {
            long bytes = named >= 0 ? named : arena.NamedBytes(root);
            return (bytes, bytes);
        }

        CanonicalNode node = arena.GetNode(root);
        long widest = 0;
        long total = 0;
        for (int field = 0; field < _fieldCount; field++)
        {
            long bytes = arena.NamedBytes(node.GetFieldIndex(field));
            widest = Math.Max(widest, bytes);
            total += bytes;
        }

        return (widest, total);
    }

    /// <summary>
    /// Writes whole blocks as one chunk or, when the writer sizes the chunks and they are more than
    /// a chunk holds, as several chunks of as nearly equal blocks as whole blocks allow, each a
    /// slice of <paramref name="node"/> rather than a copy.
    /// </summary>
    /// <param name="arena">The arena holding the rows.</param>
    /// <param name="node">The rows' node, whole blocks of them.</param>
    /// <param name="rows">The node's rows.</param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    private async ValueTask EmitWholeBlocksAsync(CanonicalArena arena, int node, int rows, CancellationToken cancellationToken)
    {
        int blocks = rows / _rowBlock;
        int most = blocks;
        if (_automaticChunks)
        {
            (long widest, long total) = ColumnBytes(arena, node);
            most = (int)(AutomaticChunkRows(widest, total, rows) / _rowBlock);
        }

        if (blocks <= most)
        {
            await EmitChunkAsync(arena, node, rows, cancellationToken).ConfigureAwait(false);
            return;
        }

        int chunks = (blocks + most - 1) / most;
        int start = 0;
        for (int chunk = 0; chunk < chunks; chunk++)
        {
            int length = (blocks - (start / _rowBlock)) / (chunks - chunk) * _rowBlock;
            int slice = CanonicalSlice.SliceAcross(arena, arena, node, start, length);
            await EmitChunkAsync(arena, slice, length, cancellationToken).ConfigureAwait(false);
            start += length;
        }
    }

    /// <summary>
    /// Takes the rows of <paramref name="staging"/>'s assembled block, node <paramref name="node"/>, as the transit's, where
    /// they wait for their chunk, the transit holding none: the staging's context becomes the transit's, and the staging
    /// takes the transit's, empty, for its next block. Its rows were copied out of the inputs' batches as it was assembled,
    /// and own their bytes, as rows that wait must.
    /// </summary>
    /// <remarks>
    /// Copied into the transit as a block that completes a chunk is, the block that makes one alone, each block of a
    /// consolidation of metric records, was copied twice, its epilogue a copy of 5 MB in the order of the blocks: 0.56 ms of
    /// the 2 ms a block took through the writer at degree 14 (2026-11-18). A list's elements a block may share whole with a
    /// batch it was cut from are compacted as they are copied into the transit, so a schema with lists still copies.
    /// </remarks>
    private void Adopt(Staging staging, int node)
    {
        _transit ??= new ScanContext?[2];
        ScanContext? empty = _transit[_current];
        _transit[_current] = staging.Context;
        staging.Context = empty ?? TransitContexts.Rent(Account);
        CanonicalArena transit = _transit[_current]!.Canonical;
        _pending.Add(node);
        _pendingRows += transit.GetNode(node).Length;
        _pendingBytes += WaitingBytes(transit, node);
    }

    /// <summary>
    /// Copies the rows of node <paramref name="root"/> into the transit arena, where they wait for their chunk; or, for rows
    /// of a lent block whose records hold nothing of their own (<paramref name="borrow"/>), keeps records of them over the
    /// caller's buffers, which the call copies before it returns if their chunk has not gone out (<see cref="OwnBorrowed"/>).
    /// </summary>
    private void Hold(CanonicalArena arena, int root, bool borrow = false)
    {
        CanonicalArena transit = Transit();
        if (borrow)
        {
            _pending.Add(transit.ReferenceFrom(arena, root));
            _borrowedPending.Add(_pending.Count - 1);
            _pendingRows += arena.GetNode(root).Length;
            _pendingBytes += WaitingBytes(transit, _pending[^1]);
            return;
        }

        int rows = arena.GetNode(root).Length;
        _pending.Add(Owned(transit, arena, root, placeRows: TransitRows(rows)));
        _pendingRows += rows;
        _pendingBytes += transit.ByteSize(_pending[^1]);
    }

    /// <summary>
    /// Copies into the transit the rows it holds over a caller's buffers, whose chunk has not gone out: before the call that
    /// lent them returns, every flight landed and every emission written, so that nothing reads them as the caller takes its
    /// buffers back.
    /// </summary>
    private void OwnBorrowed()
    {
        if (_borrowedPending.Count == 0)
        {
            return;
        }

        CanonicalArena transit = Transit();
        foreach (int at in _borrowedPending)
        {
            int borrowed = _pending[at];
            _pendingBytes -= WaitingBytes(transit, borrowed);
            _pending[at] = Owned(transit, transit, borrowed, placeRows: TransitRows(0));
            _pendingBytes += transit.ByteSize(_pending[at]);
        }

        _borrowedPending.Clear();
    }

    /// <summary>
    /// The bytes the rows of <paramref name="node"/>, a block of <paramref name="arena"/> adopted where it was assembled,
    /// count for among the bytes in transit while it waits for its chunk (<see cref="UnflushedBytes"/>): what its buffers
    /// hold, and for a shredded variant column's values, what their rows name.
    /// </summary>
    /// <remarks>
    /// A block assembled run after run holds once a value equal, byte for byte, to the one gathered before it
    /// (<c>CanonicalRuns</c>), and counted by its buffers its count depended on which rows' values were equal: what a block
    /// whose values are not put back together cannot tell. A block copied into the transit holds each row's bytes
    /// (<see cref="Hold"/>), and a column cut on the line counts what its rows name (<see cref="Gather"/>), so the count
    /// follows the rows' own bytes on the three ways a block lands. Measured on the three benches of the throughput work
    /// under 16 GiB at degree 14, 78 to 204 blocks adopted a process and the two counts apart on 26 to 204 of them: not a
    /// byte written differed (2026-11-20).
    /// </remarks>
    private long WaitingBytes(CanonicalArena arena, int node)
    {
        long bytes = arena.ByteSize(node);
        if (_shredding is not { } plans)
        {
            return bytes;
        }

        CanonicalNode block = arena.GetNode(node);
        for (int field = 0; block.Kind == CanonicalKind.Struct && field < plans.Length && field < block.FieldCount; field++)
        {
            if (plans[field] is null)
            {
                continue;
            }

            CanonicalNode column = arena.GetNode(block.GetFieldIndex(field));
            if (column.Kind == CanonicalKind.Struct && column.FieldCount == 2
                && arena.GetNode(column.GetFieldIndex(1)).Kind is CanonicalKind.VarBinView or CanonicalKind.Shredded)
            {
                int values = column.GetFieldIndex(1);
                bytes += arena.NamedBytes(values) - arena.ByteSize(values);
            }
        }

        return bytes;
    }

    /// <summary>
    /// A copy of the rows of node <paramref name="root"/> in <paramref name="into"/>, owning their bytes; its primitive
    /// values placed end to end with those copied before it there when <paramref name="placeRows"/> is not 0
    /// (<see cref="CanonicalArena.CopyFrom"/>).
    /// </summary>
    private int Owned(CanonicalArena into, CanonicalArena arena, int root, bool shareRepeats = false, int placeRows = 0) =>
        // Materialized, not borrowed: the batch's arena is the scan's and is reset as soon as the
        // caller asks for the next batch, so rows that wait must own their bytes. Narrowed before
        // it is owned, since a batch cut from a large list chunk shares that chunk's elements whole
        // and copying it as it comes would materialize the whole child; referencing then compacting
        // works on views, so the copy pays for the window alone. Narrowing here also keeps the
        // concatenation tight, because rebasing uses each chunk's whole child length.
        _mayShareChildren
            ? into.CopyFrom(into, ChunkCompactor.Compact(into, into.ReferenceFrom(arena, root)), shareRepeats, placeRows: placeRows)
            : into.CopyFrom(arena, root, shareRepeats, placeRows: placeRows);

    /// <summary>
    /// The rows the transit is expected to hold before its chunk goes out, once <paramref name="adding"/> more join it: those
    /// waiting, those staged, which join it as their block lands, and a block more. What a copy into the transit sizes the
    /// runs its values are placed in by (<see cref="Owned"/>), so that the rows of a chunk written in one call lie end to
    /// end; rows that come past it move the runs into larger ones.
    /// </summary>
    private int TransitRows(long adding) =>
        (int)Math.Min(Array.MaxLength, _pendingRows + adding + (_staging?.Rows ?? 0) + Math.Max(_rowBlock, 0));

    /// <summary>
    /// The rows below which a batch waits with the next ones rather than going through the writer
    /// alone. A batch costs the writer about the same whatever its rows, and one that waits is
    /// copied twice more: in, and into the batch the waiting ones make. Where every leaf is
    /// fixed-width a copy moves blocks, and waiting pays up to 48 to 64 rows, the more columns the
    /// fewer; a leaf of values of their own length walks its rows at every copy, and waiting pays up
    /// to 6.
    /// </summary>
    private static int StageBelow(bool fixedWidth) => fixedWidth ? 64 : 6;

    /// <summary>Whether a batch of <paramref name="rows"/> rows waits with the ones after it rather than go through the writer alone.</summary>
    private bool Stages(int rows, bool seal) =>
        !seal && _rowBlock > 0 && rows < (_stagedRows > 0 ? _stagedRows : StageBelow(_fixedWidth));

    /// <summary>Whether every leaf of <paramref name="dtype"/> holds its values at a fixed width.</summary>
    private static bool FixedWidth(DType dtype)
    {
        switch (dtype.Kind)
        {
            case DTypeKind.Null:
            case DTypeKind.Bool:
            case DTypeKind.Primitive:
            case DTypeKind.Decimal:
                return true;
            case DTypeKind.FixedSizeList:
                return FixedWidth(dtype.ElementType);
            case DTypeKind.Extension:
                return FixedWidth(dtype.StorageType);
            case DTypeKind.Struct:
                for (int i = 0; i < dtype.FieldCount; i++)
                {
                    if (!FixedWidth(dtype.GetField(i)))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Whether the rows waiting, with the ones in transit, would have the writer emit a block: they
    /// go through then, so that the blocks fall where the batches one by one would have put them. A
    /// writer that sizes its chunks cuts them at the same rows however late they come.
    /// </summary>
    private bool CompletesABlock(Staging staging) =>
        !_automaticChunks && _pendingRows + staging.Rows >= _rowBlock && _pendingBytes + staging.Bytes >= _blockBytes;

    /// <summary>
    /// Takes the runs of <paramref name="map"/>, a block of a merge's output where its rows lie in the merge's input batches,
    /// in the key's order after the rows taken before: the writer keeps a window on them and copies them when the block they
    /// complete goes through, on that block's lane, and says so to the merge's <see cref="Ledger"/>, which held them under
    /// the map until now. A full map's block goes through at once; a map the merge hands over short, as an object or the
    /// merge ends, waits with the rows after it. The map is empty once taken, for the merge's next block.
    /// </summary>
    /// <remarks>
    /// The merge handed its writer one run at a time, 1.5 million calls a consolidation of the metrics, each a call of its
    /// own through the writer's checks (2026-11-17). Before, its thread copied each run into the writer's staging as it chose
    /// it, a ninth of a consolidation's processor (2026-11-16), then what the staging still held of an input before the input
    /// moved on, and waited for the blocks in flight to copy theirs: 2.7 s over two rounds of a consolidation.
    /// </remarks>
    internal async ValueTask WriteBlockAsync(BlockMap map, CancellationToken cancellationToken)
    {
        ThrowIfDone();
        Carry();
        await DrainAsync(cancellationToken).ConfigureAwait(false);
        _acceptedRows += map.Rows;
        if (!_started)
        {
            await StartAsync(cancellationToken).ConfigureAwait(false);
        }

        Staging staging = StagingOf();
        List<MapRun> runs = map.Runs;
        if (staging.Parts.Count == 0 && runs.Count > 0)
        {
            RequireMatchingSchema(runs[0].Source.GetNode(runs[0].Root).DType);
        }

        for (int i = 0; i < runs.Count; i++)
        {
            MapRun run = runs[i];
            staging.Parts.Add(new StagedPart(run.Source, run.Root, run.Row, run.Rows, -1));
            TakeRootValidity(run.Source, run.Root, run.Row, run.Rows);
        }

        staging.Rows += map.Rows;
        staging.Bytes += map.Bytes;
        Atomic.Add(ref _decodedBytes, map.Bytes);
        Ledger?.Transfer(map, ref map.FirstRun, staging, ref staging.FirstRun);
        map.Clear();
        if (staging.Rows >= _stagedRows)
        {
            await FlyAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Takes rows <paramref name="row"/> to <paramref name="row"/> + <paramref name="rows"/> of node <paramref name="root"/> of
    /// <paramref name="source"/>, a merge's input batch, as a batch of their own, once the rows staged before them went: a run
    /// of a block or more, which a merge hands its writer whole, or any run of a writer that stages none. Nothing flies then,
    /// so the window is cut in the source itself, on the merge's thread alone. A level's objects, whose keys do not
    /// interleave, give runs of whole batches.
    /// </summary>
    internal async ValueTask WriteRunAloneAsync(CanonicalArena source, int root, int row, int rows, CancellationToken cancellationToken)
    {
        ThrowIfDone();
        Carry();
        await DrainAsync(cancellationToken).ConfigureAwait(false);
        _acceptedRows += rows;
        await UnstageAsync(cancellationToken).ConfigureAwait(false);
        await WriteCoreAsync(source, CanonicalSlice.SliceAcross(source, source, root, row, rows), seal: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The rows of a block a merge hands this writer at once (<see cref="WriteBlockAsync"/>), its staged rows; 0 for a writer
    /// that stages none, which takes every run alone (<see cref="WriteRunAloneAsync"/>).
    /// </summary>
    internal int MapRows => _rowBlock == 0 ? 0 : _stagedRows;

    /// <summary>The rows of the block being staged, not yet sent through: what a block's map completes it from.</summary>
    internal int StagingRows => _staging?.Rows ?? 0;

    /// <summary>
    /// Copies the rows the block being staged still keeps where they lie in a merge's inputs, and tells the merge's ledger:
    /// what the end of a slice of a merge asks, so that the slice's inputs can go before the next slice opens its own. The
    /// block's rows stay the same, and go through as it fills.
    /// </summary>
    internal void OwnStaged()
    {
        if (_staging is { } staging)
        {
            Own(staging);
        }
    }

    /// <summary>
    /// Ends the group of rows being taken, as the caller asks: the blocks in flight land, the whole blocks in transit end
    /// their chunk of the file, and every column that gathers writes what it holds. What the file then holds is exact: the
    /// bytes its sink took and the rows its chunks hold. The rows of the block being staged, and those in transit short of a
    /// block, stay for the chunks after.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The groups the writer ends by itself every <see cref="GroupRows"/> rows (<see cref="VortexWriteOptions.GatheredGroupRows"/>)
    /// stay where they were: an end asked for is not counted as one of them, so that the chunks of every column still end
    /// together where a reader cuts the rows between lanes, whatever ends were asked between.
    /// </para>
    /// <para>
    /// The same bytes at any degree: decided once every block in flight landed, from what the columns then hold, as the
    /// file's own chunks are.
    /// </para>
    /// </remarks>
    internal ValueTask<GroupEnd> EndGroupAsync(CancellationToken cancellationToken)
    {
        ThrowIfDone();
        return EndRowsAsync(cancellationToken);
    }

    /// <summary>As <see cref="EndGroupAsync"/>, for the writer itself, which ends its rows for want of memory while it completes its file too.</summary>
    private async ValueTask<GroupEnd> EndRowsAsync(CancellationToken cancellationToken)
    {
        await LandAsync().ConfigureAwait(false);
        if (_rowBlock > 0 && _pendingRows >= _rowBlock)
        {
            await EmitBlockAsync(cancellationToken).ConfigureAwait(false);
        }

        bool[]? emitted = Emitting(static column => column.Rows > 0);
        await EmitGatheredAsync(cancellationToken).ConfigureAwait(false);
        ReprobeTransit(emitted);

        // The flight staged next reads the columns as they stand: every flight landed.
        _lastCut = false;

        // The indexes' runs written among the chunks are the indexes', as the file's completion counts them: the data is what
        // the index budget is judged against, and the runs go out when it lets them, a burst at a time.
        return new GroupEnd(_sink.Position - (_indexes?.FileBytes ?? 0), _rowCount);
    }

    /// <summary>
    /// The columns that gather whose chunk the caller writes now, each giving its distinct table to the chunk, as
    /// <paramref name="emits"/> says; null when no row waits in transit, which their tables would have to see again.
    /// </summary>
    private bool[]? Emitting(Func<Gathering, bool> emits)
    {
        if (_pendingRows == 0 || _gathering is not { } gathering)
        {
            return null;
        }

        bool[] emitted = new bool[gathering.Length];
        bool any = false;
        for (int field = 0; field < gathering.Length; field++)
        {
            emitted[field] = gathering[field] is { } column && emits(column);
            any |= emitted[field];
        }

        return any ? emitted : null;
    }

    /// <summary>
    /// Probes the rows short of a block that stay in transit into the new distinct tables of the columns <paramref name="emitted"/>
    /// names, whose chunks just took their tables with them.
    /// </summary>
    /// <remarks>
    /// Those rows were probed into the tables the chunks took, a column still gathering keeping its table as rows are carried:
    /// probed again into those columns' new tables, as the tail a chunk of the file carries is, and into no other, whose table
    /// holds them already. Left out, a column of a few names coded those rows against a table that never saw them, and its
    /// values ran one row off the others' from there; probed again into every column, they ran off from the next rows
    /// (2026-11-21).
    /// </remarks>
    private void ReprobeTransit(bool[]? emitted)
    {
        if (emitted is null || _transit?[_current] is not { } transit)
        {
            return;
        }

        foreach (int pending in _pending)
        {
            CanonicalNode root = transit.Canonical.GetNode(pending);
            for (int field = 0; field < _fieldCount; field++)
            {
                if (emitted[field])
                {
                    _columns[field].Reprobe(transit.Canonical, _isTabular ? root.GetFieldIndex(field) : pending, 0, root.Length);
                }
            }
        }
    }

    /// <summary>
    /// The runs of a merge this writer and the merge's other writers keep where they lie in its inputs' batches, which the
    /// merge gives back once every run noted on a batch is copied; null for a writer whose rows are its own.
    /// </summary>
    internal RunLedger? Ledger { get; set; }

    /// <summary>
    /// Copies every row the writer still keeps where it lies in a merge's inputs, once its blocks in flight are through: what
    /// a merge has its writers do as it ends, before it gives its inputs' batches back.
    /// </summary>
    internal async ValueTask LetGoOfInputsAsync()
    {
        await LandAsync().ConfigureAwait(false);
        if (_staging is { } staging)
        {
            Own(staging);
        }
    }

    /// <summary>
    /// Copies the rows of <paramref name="staging"/> still held where they lie in a merge's inputs into the staging's arena,
    /// each run cut there, decoded when the input delivered an encoded column, and a list narrowed to the elements its rows
    /// name; then tells the merge's ledger they are copied.
    /// </summary>
    private void Own(Staging staging)
    {
        // Gathered in their order at once, one copy of the rows and one node; a form that gather does not take, a window of each
        // batch copied, or each run, which the block's assembly then puts in order: of 600 columns, three copies of the rows at
        // once where one does.
        if (FirstLent(staging) is >= 0 and int first && GatheredByRuns(staging, held: null, first) is >= 0 and int gathered)
        {
            List<StagedPart> parts = staging.Parts;
            parts.RemoveRange(first, parts.Count - first);
            parts.Add(new StagedPart(null, 0, 0, staging.Context.Canonical.GetNode(gathered).Length, gathered));
        }
        else if (!_mayShareChildren && Windowed(staging))
        {
            OwnWindows(staging);
        }
        else
        {
            CanonicalArena into = staging.Context.Canonical;
            List<StagedPart> parts = staging.Parts;
            for (int i = 0; i < parts.Count; i++)
            {
                StagedPart part = parts[i];
                if (part.Source is { } from)
                {
                    // A text that repeats the row before's is copied once: the rows staged are sized by the bytes they name, and
                    // the writer copies each row's bytes again as it gathers them, before any encoder sizes them.
                    int window = into.DecodedTree(CanonicalSlice.SliceAcross(from, into, part.Root, part.Row, part.Rows));
                    parts[i] = new StagedPart(null, 0, 0, part.Rows, Owned(into, into, window, shareRepeats: true));
                }
            }
        }

        Ledger?.Release(staging, ref staging.FirstRun);
    }

    /// <summary>
    /// Has the rows <paramref name="staging"/> copied, in several parts, assembled in another context than theirs, when there is
    /// little room: theirs, which the caller gives back once they are, or null. An arena gives nothing back before it is reset, and
    /// a block that waits for its chunk held the copies it was assembled from beside it.
    /// </summary>
    private ScanContext? Elsewhere(Staging staging)
    {
        List<StagedPart> parts = staging.Parts;
        if (parts.Count <= 1 || KeepsBlocks || !parts.Exists(static part => part.Source is null) || !CanonicalRuns.Takes(_schema))
        {
            return null;
        }

        ScanContext left = staging.Context;
        staging.Context = TransitContexts.Rent(Account);
        for (int i = 0; i < parts.Count; i++)
        {
            StagedPart part = parts[i];
            if (part.Source is null)
            {
                parts[i] = new StagedPart(left.Canonical, part.Node, part.Row, part.Rows, -1);
            }
        }

        return left;
    }

    /// <summary>The first of <paramref name="staging"/>'s parts whose rows lie in a merge's input still; -1 when none do.</summary>
    private static int FirstLent(Staging staging) => staging.Parts.FindIndex(static part => part.Source is not null);

    /// <summary>
    /// Whether the runs of <paramref name="staging"/> still held in a merge's inputs are copied a window of each input batch at
    /// a time rather than one by one, which then has its block gathered from the windows (<see cref="Gathered"/>): the windows
    /// are told in <see cref="Staging.Windows"/>, each run's in <see cref="Staging.RunWindows"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A run copied alone pays the slice, the decoding and the copy of every column of the schema, and its block's concatenation
    /// a piece of every column again, whatever its rows. A merge of inputs whose keys interleave closely hands its writer runs
    /// of one or two rows: 1.2 million runs for 1.8 million rows of a consolidation of 60 appended objects, which assembled its
    /// blocks in 2.9 s of 8.3 s of processor at degree 14, and 0.26 s with the windows (2026-11-18). An input's runs in a block
    /// follow one another in its batch, the rows a merge passes over between them aside, so a window over each batch holds
    /// them all at once.
    /// </para>
    /// <para>
    /// The windows cost one more pass over the block's rows, the gather, and the copy of the rows they span that no run takes;
    /// the runs copied alone, a fixed price each. The windows are taken when the runs they spare are worth more
    /// (<see cref="RunCost"/>, <see cref="PassedOverCost"/>).
    /// </para>
    /// </remarks>
    private static bool Windowed(Staging staging)
    {
        List<StagedPart> parts = staging.Parts;
        int first = 0;
        while (first < parts.Count && parts[first].Source is null)
        {
            first++;
        }

        if (first == parts.Count)
        {
            return false;
        }

        Dictionary<(CanonicalArena, int), int> windowOf = staging.WindowOf ??= [];
        List<RunWindow> windows = staging.Windows ??= [];
        if (staging.RunWindows.Length < parts.Count)
        {
            staging.RunWindows = new int[Math.Max(parts.Count, staging.RunWindows.Length * 2)];
        }

        int runs = 0;
        long rows = 0;
        for (int i = first; i < parts.Count; i++)
        {
            StagedPart part = parts[i];
            if (part.Source is not { } from)
            {
                continue;
            }

            ref int window = ref CollectionsMarshal.GetValueRefOrAddDefault(windowOf, (from, part.Root), out bool exists);
            if (!exists)
            {
                window = windows.Count;
                windows.Add(new RunWindow(from, part.Root, part.Row, part.Row + part.Rows));
            }
            else
            {
                ref RunWindow known = ref CollectionsMarshal.AsSpan(windows)[window];
                known.Row = Math.Min(known.Row, part.Row);
                known.End = Math.Max(known.End, part.Row + part.Rows);
            }

            staging.RunWindows[i] = window;
            runs++;
            rows += part.Rows;
        }

        windowOf.Clear();
        long spanned = 0;
        foreach (RunWindow window in windows)
        {
            spanned += window.End - window.Row;
        }

        if ((long)(runs - windows.Count) * RunCost > rows + ((spanned - rows) * PassedOverCost))
        {
            return true;
        }

        windows.Clear();
        return false;
    }

    /// <summary>
    /// The rows a block's gather goes through for the price of one run copied alone, measured on the metrics schema at degree
    /// 14 (2026-11-18): past its rows' bytes, a run cost 1.7 µs to copy and 0.75 µs to concatenate, and a row 14 ns to gather.
    /// A consolidation of 51.8 million rows assembled its 1.52 million runs in 6.3 s of processor, and its 0.50 million windows
    /// in 4.5 s. Both prices grow with the columns, which the ratio leaves out.
    /// </summary>
    private const int RunCost = 170;

    /// <summary>
    /// The rows a block's gather goes through for the price of one row a window copies that no run takes, which a merge passed
    /// over: a row cost 64 ns to copy on the metrics schema (2026-11-18), against 14 ns to gather.
    /// </summary>
    private const int PassedOverCost = 5;

    /// <summary>
    /// Copies each window <see cref="Windowed"/> told of <paramref name="staging"/> into its arena, decoded, then has each run
    /// name its rows there: its part becomes rows of the window's node, which <see cref="Assemble"/> gathers.
    /// </summary>
    private void OwnWindows(Staging staging) => Windows(staging, owned: true);

    /// <summary>
    /// Has each window <see cref="Windowed"/> told of <paramref name="staging"/> sliced in its arena, decoded, and copied when
    /// <paramref name="owned"/>, or left over its input batch's bytes otherwise; then has each run name its rows there.
    /// </summary>
    private void Windows(Staging staging, bool owned)
    {
        CanonicalArena into = staging.Context.Canonical;
        Span<RunWindow> windows = CollectionsMarshal.AsSpan(staging.Windows!);
        for (int w = 0; w < windows.Length; w++)
        {
            ref RunWindow window = ref windows[w];
            int slice = into.DecodedTree(CanonicalSlice.SliceAcross(window.Source, into, window.Root, window.Row, window.End - window.Row));
            window.Node = owned ? Owned(into, into, slice, shareRepeats: true) : slice;
        }

        List<StagedPart> parts = staging.Parts;
        for (int i = 0; i < parts.Count; i++)
        {
            StagedPart part = parts[i];
            if (part.Source is not null)
            {
                RunWindow window = windows[staging.RunWindows[i]];
                parts[i] = new StagedPart(null, 0, part.Row - window.Row, part.Rows, window.Node);
            }
        }

        staging.Windows!.Clear();
        staging.Gathers = true;
    }

    /// <summary>
    /// The rows of <paramref name="staging"/> as one node of its arena: those still held in a merge's inputs copied, and every
    /// part concatenated, or gathered from the windows they were copied in. Its parts are let go.
    /// </summary>
    private int Assemble(Staging staging)
    {
        // A block its caller lends, one part cut where its rows lie: assembled where they lie, as records of the staging's
        // arena over the caller's buffers, which the caller keeps until the block's chunk is emitted (WriteInBlocksAsync).
        if (staging.Lent)
        {
            staging.Lent = false;
            List<StagedPart> lent = staging.Parts;
            if (lent.Count == 1 && lent[0].Source is { } source && !_mayShareChildren && RunsHeld(staging) is null)
            {
                StagedPart part = lent[0];
                CanonicalArena into = staging.Context.Canonical;
                int sliced = CanonicalSlice.SliceAcross(source, into, part.Root, part.Row, part.Rows);
                int where = into.DecodedTree(sliced);
                staging.BorrowsOnly = where == sliced;
                staging.Gathers = false;
                lent.Clear();
                Ledger?.Release(staging, ref staging.FirstRun);
                return where;
            }
        }

        // Runs still in a merge's inputs: each column gathered run after run from the inputs' batches, in one pass. Which
        // variant columns' rows are taken from what the inputs took of them is decided first: it decides what is gathered
        // of their values.
        bool[]? held = RunsHeld(staging);
        ScanContext? left = Elsewhere(staging);
        try
        {
            if (GatheredByRuns(staging, held) is >= 0 and int assembled)
            {
                TakeRuns(staging, assembled, held);
                staging.Gathers = false;
                staging.Parts.Clear();
                Ledger?.Release(staging, ref staging.FirstRun);
                return assembled;
            }
        }
        finally
        {
            if (left is not null)
            {
                TransitContexts.Return(left);
            }
        }

        if (held is not null)
        {
            Array.Clear(held);
        }

        // A form the gather by runs does not take, lists that share their elements: a window of each batch, gathered where
        // they lie, then copied once. Each window copied first, then the windows concatenated and their rows gathered, paid the copy of
        // every node of the schema for each of a block's eighty windows of metric records, half of its assembly's 630 µs
        // (2026-11-18).
        if (!_mayShareChildren && Windowed(staging))
        {
            CanonicalArena into = staging.Context.Canonical;
            Windows(staging, owned: false);
            int gathered = into.CopyFrom(into, Gathered(staging), shareRepeats: true);
            staging.Gathers = false;
            staging.Parts.Clear();
            Ledger?.Release(staging, ref staging.FirstRun);
            return gathered;
        }

        Own(staging);
        ScanContext context = staging.Context;
        List<StagedPart> parts = staging.Parts;
        int node;
        if (staging.Gathers)
        {
            node = Gathered(staging);
            staging.Gathers = false;
        }
        else if (parts.Count == 1)
        {
            node = parts[0].Node;
        }
        else
        {
            if (staging.Order.Length < parts.Count)
            {
                staging.Order = new int[Math.Max(parts.Count, staging.Order.Length * 2)];
            }

            for (int i = 0; i < parts.Count; i++)
            {
                staging.Order[i] = parts[i].Node;
            }

            node = CanonicalConcat.Concat(context.Decode, _schema, staging.Rows, staging.Order.AsSpan(0, parts.Count));
        }

        parts.Clear();
        return node;
    }

    /// <summary>
    /// The rows of <paramref name="staging"/> from its part <paramref name="first"/> on, some still held where they lie in a
    /// merge's inputs, gathered run after run into one node of its arena that owns its bytes (<see cref="CanonicalRuns"/>): each
    /// column in one pass over the runs, a text that repeats the one copied last viewing its bytes. -1 when no run lies in an
    /// input nor names rows of a window copied before, or when the schema holds a form the gather does not take, the staging then
    /// left as it was.
    /// </summary>
    /// <remarks>
    /// A window of each batch sliced, the windows concatenated, the runs' rows gathered by their indices and the result
    /// copied gave the same node, every fixed value and every view copied three times over: 16.6 % of the processor of a
    /// consolidation of 74 appends of metric records, whose blocks take 240 runs of 80 batches each (2026-11-18).
    /// </remarks>
    private int GatheredByRuns(Staging staging, bool[]? held = null, int first = 0)
    {
        if ((!staging.Gathers && FirstLent(staging) < 0) || !CanonicalRuns.Takes(_schema))
        {
            return -1;
        }

        ReadOnlySpan<StagedPart> parts = CollectionsMarshal.AsSpan(staging.Parts)[first..];

        // The batches the runs lie in, in the order their first run comes, a part the staging owns a batch of its own; the
        // runs kept as integers in the room the gather by indices keeps its rows in.
        CanonicalArena into = staging.Context.Canonical;
        Dictionary<(CanonicalArena, int), int> windowOf = staging.WindowOf ??= [];
        List<RunWindow> windows = staging.Windows ??= [];
        windows.Clear();
        const int RunInts = 3;
        if (staging.Picks.Length < RunInts * parts.Length)
        {
            staging.Picks = new int[Math.Max(RunInts * parts.Length, staging.Picks.Length * 2)];
        }

        Span<CanonicalRuns.Run> runs = MemoryMarshal.Cast<int, CanonicalRuns.Run>(staging.Picks.AsSpan(0, RunInts * parts.Length));
        int rows = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            StagedPart part = parts[i];
            (CanonicalArena arena, int node) = part.Source is { } from ? (from, part.Root) : (into, part.Node);
            ref int window = ref CollectionsMarshal.GetValueRefOrAddDefault(windowOf, (arena, node), out bool exists);
            if (!exists)
            {
                window = windows.Count;
                windows.Add(new RunWindow(arena, node, part.Row, part.Row + part.Rows));
            }
            else
            {
                ref RunWindow known = ref CollectionsMarshal.AsSpan(windows)[window];
                known.Row = Math.Min(known.Row, part.Row);
                known.End = Math.Max(known.End, part.Row + part.Rows);
            }

            runs[i] = new CanonicalRuns.Run(window, part.Row, part.Rows);
            rows += part.Rows;
        }

        windowOf.Clear();
        try
        {
            return CanonicalRuns.Gather<RunWindow>(staging.Context.Decode, _schema, CollectionsMarshal.AsSpan(windows), runs, rows, held);
        }
        finally
        {
            windows.Clear();
        }
    }

    /// <summary>
    /// Which variant columns of <paramref name="staging"/>'s block take their rows from what the merge's inputs took of
    /// them (<see cref="TakeRuns"/>), by field, in the flight's <see cref="Flight.RunsTaken"/>: those the inputs take as
    /// their own shreddings hold them (<see cref="RunLedger.Takes"/>) whose every run lies in a batch that holds the
    /// column's values not put back together, under a shredding of the column's plan made ready for ranges
    /// (<see cref="HeldBy"/>). Their values are then gathered not put back either. Null when none does, or for a block no
    /// flight takes: a writer on one lane, which reads its rows.
    /// </summary>
    private bool[]? RunsHeld(Staging staging)
    {
        if (Ledger?.Takes is not { } takes || _shredding is not { } plans || staging.Flight is not { } flight)
        {
            return null;
        }

        flight.SizeShreds(_fieldCount);
        bool[] held = flight.RunsTaken;
        List<StagedPart> parts = staging.Parts;
        bool any = false;
        for (int field = 0; field < _fieldCount; field++)
        {
            held[field] = false;
            if (plans[field] is not { } plan || TakeOf(takes, plan) is null)
            {
                continue;
            }

            // Runs too short on average are read (WorthTaking): their values are put back as they are gathered.
            bool every = parts.Count > 0 && (long)parts.Count * TakenRunRows <= staging.Rows;
            for (int i = 0; i < parts.Count && every; i++)
            {
                every = parts[i].Source is { } source && HeldBy(source, parts[i].Root, field, plan, out _) is not null;
            }

            held[field] = every;
            any |= every;
        }

        return any ? held : null;
    }

    /// <summary>
    /// What took the rows of variant column <paramref name="field"/> of the batch whose root is <paramref name="root"/> in
    /// <paramref name="source"/>, a merge's input's, and the row of it the batch's first row is in
    /// <paramref name="first"/>: a shredding of <paramref name="plan"/> made ready for ranges, told beside the column's
    /// values, which are not put back together. Null for a batch whose values are, or were taken under another plan.
    /// </summary>
    private static VariantShredder.Shredding? HeldBy(CanonicalArena source, int root, int field, VariantShredding plan, out int first)
    {
        first = 0;
        CanonicalNode column = source.GetNode(source.GetNode(root).GetFieldIndex(field));
        if (column.Kind != CanonicalKind.Struct || column.FieldCount != 2)
        {
            return null;
        }

        int values = column.GetFieldIndex(1);
        return source.GetNode(values).Kind == CanonicalKind.Shredded && source.PutBack(values) < 0
            && source.TryTaken(values, out CanonicalArena.ITakenRows? rows, out first)
            && rows is VariantShredder.Shredding taken && taken.Indexed && ReferenceEquals(taken.Plan, plan)
            ? taken
            : null;
    }

    /// <summary>
    /// Has the flight of <paramref name="staging"/>, a block gathered run after run into node <paramref name="assembled"/>,
    /// take its rows of each variant column <paramref name="held"/> names (<see cref="RunsHeld"/>) from what the merge's
    /// inputs took of each run's batch (<see cref="VariantShredder.Shredding.AppendRange"/>): the column's item of the
    /// flight then reads no row (<see cref="Flight.TakeBlock"/>), and the block's values of the column, gathered not put
    /// back together, are put back by what the flight took when a reader asks for them. Tells the inputs whether a block
    /// as this one is worth it (<see cref="WorthTaking"/>), which the windows they decode next follow. Before the runs'
    /// batches are let go.
    /// </summary>
    private void TakeRuns(Staging staging, int assembled, bool[]? held)
    {
        if (Ledger?.Takes is not { } takes || _shredding is not { } plans || staging.Flight is not { } flight)
        {
            return;
        }

        CanonicalArena into = staging.Context.Canonical;
        List<StagedPart> parts = staging.Parts;
        for (int field = 0; field < _fieldCount; field++)
        {
            if (plans[field] is not { } plan || TakeOf(takes, plan) is not { } take)
            {
                continue;
            }

            take.Note(WorthTaking(into, into.GetNode(assembled).GetFieldIndex(field), parts.Count));
            if (held is null || !held[field])
            {
                continue;
            }

            VariantShredder.Shredding block = flight.BeginBlock(field, plan, Account);
            int at = 0;
            foreach (StagedPart part in parts)
            {
                VariantShredder.Shredding taken = HeldBy(part.Source!, part.Root, field, plan, out int first)!;
                block.AppendRange(taken, first + part.Row, part.Rows, at);
                at += part.Rows;
            }
        }
    }

    /// <summary>
    /// Puts back together, in <paramref name="arena"/>, the values of each variant column <paramref name="which"/> names of
    /// the block at <paramref name="root"/>, gathered not put back (<see cref="RunsHeld"/>), by what
    /// <paramref name="flight"/> took of the block's runs (<see cref="TakeRuns"/>), and has the block name them: a root
    /// of the same rows, whose columns named hold their values as any block's do. On the thread that owns the arena, before
    /// anything reads the block's rows of those columns.
    /// </summary>
    /// <returns>The block's root: <paramref name="root"/> itself when no column named held values not put back.</returns>
    private int PutBack(Flight flight, CanonicalArena arena, int root, ReadOnlySpan<bool> which)
    {
        // Read before anything is added: the additions may move the records.
        CanonicalNode block = arena.GetNode(root);
        DType dtype = block.DType;
        int rows = block.Length;
        Validity validity = block.Validity;
        using Scratch<int> fieldScratch = new Scratch<int>(_fieldCount, stackalloc int[StackFields]);
        Span<int> fields = fieldScratch.Span;
        for (int field = 0; field < _fieldCount; field++)
        {
            fields[field] = block.GetFieldIndex(field);
        }

        bool any = false;
        for (int field = 0; field < which.Length; field++)
        {
            if (!which[field])
            {
                continue;
            }

            CanonicalNode variant = arena.GetNode(fields[field]);
            if (variant.Kind != CanonicalKind.Struct || variant.FieldCount != 2)
            {
                continue;
            }

            int metadata = variant.GetFieldIndex(0);
            int values = variant.GetFieldIndex(1);
            if (arena.GetNode(values).Kind != CanonicalKind.Shredded)
            {
                continue;
            }

            DType variantType = variant.DType;
            Validity variantValidity = variant.Validity;
            int twin = arena.MaterializeShredded(values, flight.Blocks[field]!, 0);
            fields[field] = arena.AddStruct(variantType, rows, variantValidity, [metadata, twin]);
            any = true;
        }

        return any ? arena.AddStruct(dtype, rows, validity, fields) : root;
    }

    /// <summary>
    /// Variant column <paramref name="field"/> of <paramref name="flight"/>'s block lent to <paramref name="into"/>, an
    /// arena of the caller's own, its values, which the flight holds not put back together, put back there by what the
    /// flight took of the block's runs: the block's arena is read by the flight's items, and takes nothing.
    /// </summary>
    private static int PutBackInto(CanonicalArena into, Flight flight, int field)
    {
        int lent = into.ReferenceFrom(flight.Arena, flight.FieldNodes[field]);
        CanonicalNode variant = into.GetNode(lent);
        int metadata = variant.GetFieldIndex(0);
        int values = variant.GetFieldIndex(1);
        if (into.GetNode(values).Kind != CanonicalKind.Shredded)
        {
            return lent;
        }

        DType dtype = variant.DType;
        int length = variant.Length;
        Validity validity = variant.Validity;
        int twin = into.MaterializeShredded(values, flight.Blocks[field]!, 0);
        return into.AddStruct(dtype, length, validity, [metadata, twin]);
    }

    /// <summary>
    /// Puts back together the values of every variant column of <paramref name="staging"/>'s block at <paramref name="node"/>
    /// that its flight's assembly gathered not put back (<see cref="PutBack"/>), for a block that goes through alone, every
    /// row of it read: the block's root after it.
    /// </summary>
    private int PutBackWhole(Staging staging, int node)
    {
        if (node < 0 || staging.Flight is not { } flight || !flight.RunsTaken.AsSpan().Contains(true))
        {
            return node;
        }

        int whole = PutBack(flight, staging.Context.Canonical, node, flight.RunsTaken);
        Array.Clear(flight.RunsTaken);
        if (_line is { } line)
        {
            line.BlocksPutBack++;
        }

        return whole;
    }

    /// <summary>What takes the column written under <paramref name="plan"/> among <paramref name="takes"/>; null for none.</summary>
    private static VariantTake? TakeOf(VariantTake[] takes, VariantShredding plan)
    {
        foreach (VariantTake take in takes)
        {
            if (ReferenceEquals(take.Plan, plan))
            {
                return take;
            }
        }

        return null;
    }

    /// <summary>
    /// The rows a run of a block holds at least, on average, for the block's rows of a variant column to be taken from what
    /// the merge's inputs took of them rather than read: a run costs each node of the shredding its place in the batch's.
    /// </summary>
    private const int TakenRunRows = 4;

    /// <summary>
    /// Whether the rows of variant column <paramref name="column"/> of a block of <paramref name="runs"/> runs, gathered in
    /// <paramref name="arena"/>, are worth taking from what the merge's inputs took of them rather than read
    /// (<see cref="TakeRuns"/>): runs long enough on average, and few rows that repeat the row before, which a read takes
    /// again at once, a run at a time, and which a range takes whole each.
    /// </summary>
    private static bool WorthTaking(CanonicalArena arena, int column, int runs)
    {
        CanonicalNode variant = arena.GetNode(column);
        int rows = variant.Length;
        if (variant.Kind != CanonicalKind.Struct || variant.FieldCount != 2 || (long)runs * TakenRunRows > rows)
        {
            return false;
        }

        CanonicalNode metadata = arena.GetNode(variant.GetFieldIndex(0));
        CanonicalNode value = arena.GetNode(variant.GetFieldIndex(1));
        if (metadata.Kind != CanonicalKind.VarBinView || value.Kind is not (CanonicalKind.VarBinView or CanonicalKind.Shredded))
        {
            return false;
        }

        // A row whose views are the row before's repeats it: the gather has the rows that repeat view one copy, and a
        // row not put back together that repeats the row before it in its run name what that row names.
        ReadOnlySpan<Int128> values = MemoryMarshal.Cast<byte, Int128>(value.Kind == CanonicalKind.Shredded ? value.HollowViews.Span : value.Views.Span)[..rows];
        ReadOnlySpan<Int128> metadatas = MemoryMarshal.Cast<byte, Int128>(metadata.Views.Span)[..rows];
        int repeats = 0;
        for (int row = 1; row < rows; row++)
        {
            repeats += values[row] == values[row - 1] && metadatas[row] == metadatas[row - 1] ? 1 : 0;
        }

        return 2L * repeats <= rows;
    }

    /// <summary>
    /// The rows of <paramref name="staging"/>, whose parts name rows of the nodes they were copied in, as one node: the nodes
    /// concatenated once each, and the rows gathered from them in the parts' order.
    /// </summary>
    private int Gathered(Staging staging)
    {
        ScanContext context = staging.Context;
        CanonicalArena into = context.Canonical;
        List<StagedPart> parts = staging.Parts;
        Dictionary<int, int> starts = staging.NodeStarts ??= [];
        if (staging.Order.Length < parts.Count)
        {
            staging.Order = new int[Math.Max(parts.Count, staging.Order.Length * 2)];
        }

        if (staging.Picks.Length < staging.Rows)
        {
            staging.Picks = new int[Math.Max(staging.Rows, staging.Picks.Length * 2)];
        }

        Span<int> picks = staging.Picks;
        int nodes = 0;
        int total = 0;
        int picked = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            StagedPart part = parts[i];
            ref int start = ref CollectionsMarshal.GetValueRefOrAddDefault(starts, part.Node, out bool exists);
            if (!exists)
            {
                start = total;
                staging.Order[nodes++] = part.Node;
                total += into.GetNode(part.Node).Length;
            }

            int from = start + part.Row;
            for (int row = 0; row < part.Rows; row++)
            {
                picks[picked++] = from + row;
            }
        }

        starts.Clear();
        int all = CanonicalConcat.Concat(context.Decode, _schema, total, staging.Order.AsSpan(0, nodes));
        return Compute.CanonicalFilter.Apply(into, all, picks[..picked]);
    }

    /// <summary>
    /// Rows <see cref="Row"/> to <see cref="End"/> of node <see cref="Root"/> of a merge's input batch <see cref="Source"/>,
    /// which hold every run a block takes of it, and the node of the block's arena they were copied in.
    /// </summary>
    private struct RunWindow(CanonicalArena source, int root, int row, int end) : CanonicalRuns.ISource
    {
        internal readonly CanonicalArena Source = source;
        internal readonly int Root = root;
        internal int Row = row;
        internal int End = end;
        internal int Node = -1;

        readonly CanonicalArena CanonicalRuns.ISource.Arena => Source;

        readonly int CanonicalRuns.ISource.Node => Root;

        readonly int CanonicalRuns.ISource.First => Row;

        readonly int CanonicalRuns.ISource.End => End;
    }

    /// <summary>
    /// What a staging holds of its rows, in their order: a node of its own arena (<see cref="Node"/>), or, while
    /// <see cref="Source"/> is set, rows <see cref="Row"/> on of node <see cref="Root"/> of a merge's input batch, copied when
    /// their block goes through.
    /// </summary>
    private readonly record struct StagedPart(CanonicalArena? Source, int Root, int Row, int Rows, int Node);

    /// <summary>The staging the rows go into: the one under way, or the one the rows staged before last left, once landed.</summary>
    private Staging StagingOf()
    {
        if (_staging is null)
        {
            _staging = _landed ?? SpareStaging();
            _landed = null;
        }

        return _staging;
    }

    /// <summary>Copies a small batch in with the ones waiting before it: in the staging the rows staged before last left, once landed.</summary>
    private Staging Stage(CanonicalArena arena, int root, int rows)
    {
        Staging staging = StagingOf();
        CanonicalArena into = staging.Context.Canonical;
        // A text that repeats the row before's is copied once: the rows staged are sized by the bytes they name, and the
        // writer copies each row's bytes again as it gathers them, before any encoder sizes them.
        int owned = Owned(into, arena, root, shareRepeats: true);
        staging.Parts.Add(new StagedPart(null, 0, 0, rows, owned));
        staging.Rows += rows;
        long bytes = into.NamedBytes(owned);
        staging.Bytes += bytes;
        Atomic.Add(ref _decodedBytes, bytes);
        return staging;
    }

    /// <summary>
    /// Sends the rows staged, a merge's batch of <see cref="VortexWriteOptions.StagedRows"/>, through the writer: on a lane
    /// of the session's of their own when one is free, the caller going on to stage the next ones meanwhile; on the
    /// caller's otherwise, as any other staged rows. The rows staged before land first, so that the batches go through one
    /// at a time and in order: the file is the same either way.
    /// </summary>
    /// <remarks>
    /// The merge and the writer took turns on one thread: at degree 14, the merge's thread spent 46 % of the job's processor
    /// time, and every block the writer's lanes ingested waited for it.
    /// </remarks>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder))]
    private async ValueTask FlyAsync(CancellationToken cancellationToken)
    {
        Staging staging = _staging!;
        if (UsesLine)
        {
            // The line made now: the blocks that went through one at a time before it land first.
            if (_line is null)
            {
                await LandAsync().ConfigureAwait(false);
            }

            await FlyOnLineAsync(staging, cancellationToken).ConfigureAwait(false);
            return;
        }

        _isShort = !_memory.Room.HasRoomFor(BlockTaken(staging) + staging.Bytes);
        long raised = await HoldRoomAsync(BlockTaken(staging), cancellationToken).ConfigureAwait(false);
        try
        {
            await FlyOffLineAsync(staging, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _memory.Close(raised);
        }
    }

    /// <summary><see cref="FlyAsync"/> off the writer's line, the block's room held.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder))]
    private async ValueTask FlyOffLineAsync(Staging staging, CancellationToken cancellationToken)
    {
        LaneBudget? budget = _lanes > 1 ? _budget : null;

        // The block is assembled at once, a unit of the writer's crew that a loop runs while the block before it still goes through:
        // its runs copied out of the merge's inputs and concatenated, a third of a block's time on the one lane the blocks
        // pass through one after another (2026-11-16). Two blocks may be assembled side by side. Assembled one after
        // another, the blocks made a chain of 6 s of a consolidation's 9.6 (2026-11-17). Its copies done, the merge's ledger
        // says so, and the merge gives back the input batches no run of a writer is left on.
        bool offered = _lanes > 1;
        if (offered)
        {
            (staging.Assembly ??= new AssemblyUnit(this, staging)).Offer(Crew);
        }
        else
        {
            staging.Assembled = Assemble(staging);
        }

        try
        {
            await LandAsync().ConfigureAwait(false);
        }
        catch
        {
            // The block before failed: this one's assembly ends before the writer, failing, gives its staging up.
            if (offered)
            {
                try
                {
                    await staging.Assembly!.RunOrWaitAsync(Crew).ConfigureAwait(false);
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    // The writer fails with the block before's failure, which the caller meets.
                    VortexTelemetry.LetGo(failure, "writer.block_after_failure");
                }
            }

            throw;
        }

        // The flight before landed: this one is the next.
        _flown++;
        if (budget is null || !Execution.Lanes.TryTake(budget, out long entered))
        {
            // No lane free: the block goes through on the merge's thread, and its staging takes the next rows.
            if (offered)
            {
                await staging.Assembly!.RunOrWaitAsync(Crew).ConfigureAwait(false);
            }

            await WriteStagedAsync(staging, cancellationToken, flown: true).ConfigureAwait(false);
            return;
        }

        _staging = null;
        _flying = staging;
        BatchesFlown++;
        _flight = Execution.Lanes.RunOnAsync(
            budget,
            entered,
            async () =>
            {
                // Its assembly, run here on the flight's lane when no loop took it yet.
                await staging.Assembly!.RunOrWaitAsync(Crew).ConfigureAwait(false);
                await WriteStagedAsync(staging, cancellationToken, flown: true).ConfigureAwait(false);
            });
    }

    /// <summary>
    /// <see cref="FlyAsync"/> on the writer's line: the block admitted as the next flight and its assembly offered, then the
    /// flights up to the one <see cref="FlightDepth"/> back waited for, the entries ready run meanwhile.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder))]
    private async ValueTask FlyOnLineAsync(Staging staging, CancellationToken cancellationToken)
    {
        FlightLine line = Line;

        // Up to FlightDepth blocks in flight while there is room for them. Otherwise the blocks before this one land
        // and the chunks in emission end before the block is assembled, its rows copied out of the merge's inputs, and it
        // goes through alone: the file is the same either way. The wait came after the copy, which the writer then held
        // beside everything in the air.
        bool alone = !_memory.Room.HasRoomFor(BlockTaken(staging) + staging.Bytes);
        if (alone)
        {
            FlightsHeldBack++;

            await line.SettleAsync(_flown, quietly: false, cancellationToken).ConfigureAwait(false);
        }

        if (alone)
        {
            // What the last block's counts read, which the next one attaches: no block is to hold it beside this one's.
            FlushAttach();
        }

        // No flight is in the air as it changes to true, nor as it changes back.
        _isShort = alone;

        // What the block's copies take, lent before the first is offered; what of it no block took goes back once the block landed (Epilogue).
        long raised = await HoldRoomAsync(BlockTaken(staging), cancellationToken).ConfigureAwait(false);
        long flight = NextFlight();
        _staging = null;
        BatchesFlown++;
        line.Admit(staging, flight);
        staging.Flight!.Raised = raised;
        (staging.Assembly ??= new AssemblyUnit(this, staging)).Offer(Crew);
        await line.SettleAsync(alone ? flight : flight - FlightDepth + 1, quietly: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What the assembly of <paramref name="staging"/>'s block takes: the bytes its rows name, copied out of the merge's
    /// inputs, less what its arena holds already, the rows staged by copy and the blocks it kept of the block before; but the whole
    /// of them when rows staged by copy are put in order with others, which copies them again (<see cref="Assemble"/>).
    /// </summary>
    private static long BlockCopied(Staging staging) =>
        staging.Parts.Count > 1 && staging.Parts.Exists(static part => part.Source is null)
            ? staging.Bytes
            : Math.Max(0, staging.Bytes - staging.Context.Canonical.HeldBytes(out _));

    /// <summary>
    /// What <paramref name="staging"/>'s block takes until it landed: its assembly (<see cref="BlockCopied"/>), and its rows copied
    /// once more, in with what its columns gather, or into transit, where they wait for their chunk.
    /// </summary>
    /// <remarks>
    /// Lent for its assembly alone, a block took its second copy past the budget, and its third, from transit into the columns:
    /// 20 MiB over the 64 of a job.
    /// </remarks>
    private long BlockTaken(Staging staging) => BlockCopied(staging) + staging.Bytes + CountedTaken(staging.Rows);

    /// <summary>What the values of <paramref name="rows"/> rows take beside the columns, for their counts: none once a block that landed left the room.</summary>
    private long CountedTaken(int rows) =>
        Volatile.Read(ref _spareCounted) is null or { Count: 0 } ? _indexes?.CountedRowsBytes(rows) ?? 0 : 0;

    /// <summary>
    /// Whether the block going through has no room for its rows to wait in transit, from which its columns gather them once more: it
    /// then makes a chunk of the file alone, when every column gathers (<see cref="GathersAll"/>), its columns taking their rows
    /// where they were assembled. Each column's own chunks are cut by its bytes all the same. On the flow that drives the writer,
    /// while no other block is in the air.
    /// </summary>
    private bool _isShort;

    /// <summary>Whether every column gathers its rows until they make a chunk of its own.</summary>
    private bool GathersAll => _gathering is { } gathering && !Array.Exists(gathering, static column => column is null);

    /// <summary>The rows of a chunk of the file, <paramref name="chunk"/> with room for them, for a block of <paramref name="rows"/> beside <paramref name="pending"/> in transit.</summary>
    private long ChunkWithin(long chunk, long pending, int rows) =>
        _isShort && GathersAll && rows % _rowBlock == 0 ? Math.Min(chunk, Math.Max(pending + rows, _leastChunkBlocks * _rowBlock)) : chunk;


    /// <summary>The assembly of a staging's block, a unit of the writer's crew (<see cref="Assemble"/>).</summary>
    private sealed class AssemblyUnit(VortexFileWriter writer, Staging staging) : AheadUnit
    {
        protected override void Execute() => staging.Assembled = writer.Assemble(staging);

        /// <summary>
        /// On the line, the block's prologue may run, in order: told once the unit's result is set, since the flight may go
        /// all the way through and its staging be staged and offered again before a loop that ran the unit leaves it.
        /// </summary>
        protected override void Ended()
        {
            if (staging.Flight is not null)
            {
                writer._line?.Assembled(staging);
            }
        }
    }

    /// <summary>
    /// Waits for the rows in flight to have gone through, throwing what failed them, and keeps their staging for the rows
    /// staged after the next ones: before anything else changes the writer, a caller's declarations at the end among them.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder))]
    internal async ValueTask LandAsync()
    {
        if (_line is { } line)
        {
            // Every flight on the line, then the distinct values of the last one, which no flight after it attaches.
            await line.SettleAsync(_flown, quietly: false, CancellationToken.None).ConfigureAwait(false);
            FlushAttach();
        }

        if (_flight is not { } flight)
        {
            return;
        }

        try
        {
            await Execution.HeldLane.AwaitAsync(new ValueTask(flight)).ConfigureAwait(false);
        }
        finally
        {
            _flight = null;
            _landed = _flying;
            _flying = null;
        }
    }

    /// <summary>
    /// Waits for the rows in flight whatever becomes of them, before the writer is given up, which releases what they write
    /// with: what failed them failed a write the caller abandons, and is observed here rather than thrown.
    /// </summary>
    internal async ValueTask SettleAsync()
    {
        if (_line is { } line)
        {
            await line.SettleAsync(_flown, quietly: true, CancellationToken.None).ConfigureAwait(false);
        }

        if (_flight is { } flight)
        {
            await flight.ContinueWith(static done => _ = done.Exception, TaskScheduler.Default).ConfigureAwait(false);
            _flight = null;
            _landed = _flying;
            _flying = null;
        }

        // And the chunks in emission, which write with the lanes and contexts the abandon releases.
        await SettleEmissionsAsync().ConfigureAwait(false);
    }

    /// <summary>Writes the small batches waiting, as one batch of all their rows, and drops them: the rows in flight land first.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <param name="ends">Whether the file ends with them, or with rows the caller hands over beside them.</param>
    private async ValueTask UnstageAsync(CancellationToken cancellationToken, bool ends = false)
    {
        await LandAsync().ConfigureAwait(false);
        if (_staging is { Rows: > 0 } staging)
        {
            _isShort = !_memory.Room.HasRoomFor(BlockTaken(staging) + staging.Bytes);
            long raised = await HoldRoomAsync(BlockTaken(staging), cancellationToken).ConfigureAwait(false);
            try
            {
                await WriteStagedAsync(staging, cancellationToken, ends: ends).ConfigureAwait(false);
            }
            finally
            {
                _memory.Close(raised);
            }
        }
    }

    /// <summary>Writes the small batches <paramref name="staging"/> holds, as one batch of all their rows, and drops them.</summary>
    /// <param name="staging">The staging.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <param name="flown">
    /// Whether it is the last flight flown off the writer's line, which counts what its block names (<see cref="Weights"/>):
    /// the thread that hands the rows over flies no other until it lands.
    /// </param>
    /// <param name="ends">
    /// Whether the file's last chunk takes them: short of a block, with nothing in transit before them, they wait for it where
    /// they were assembled (<see cref="Adopt"/>). Copied into the transit, they were held twice as an object ended, where
    /// a job has the least room left.
    /// </param>
    private async ValueTask WriteStagedAsync(Staging staging, CancellationToken cancellationToken, bool flown = false, bool ends = false)
    {
        // Rows the caller lends are not the writer's to keep: those are copied.
        bool adopts = ends && staging is { Lent: false, Assembled: < 0 } && staging.Rows < _rowBlock && _pendingRows == 0 && !_mayShareChildren;

        // The rows still held where they lie in a merge's inputs are copied now, and concatenated: a block that flies was
        // assembled on its lane already, while the block before it went through. What it names is counted as it was
        // assembled, as a block on the line counts it at its prologue, before any of its values are put back together.
        int rows = staging.Rows;
        int assembled = staging.Assembled >= 0 ? staging.Assembled : Assemble(staging);
        ScanContext context = staging.Context;
        if (flown && Weights is { } weights)
        {
            weights.Weigh(_flown - 1, ColumnBytes(context.Canonical, assembled).Total);
        }

        int node = PutBackWhole(staging, assembled);
        staging.Assembled = -1;
        staging.Rows = 0;
        staging.Bytes = 0;
        try
        {
            // Their paths counted on other lanes while they are taken, done before their arena is reset.
            bool counting = _census is not null && CountPaths(context.Canonical, node, rows);
            try
            {
                _borrowing = staging.BorrowsOnly;
                staging.BorrowsOnly = false;
                try
                {
                    if (adopts)
                    {
                        await IngestAsync(context.Canonical, node).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteDecodedAsync(context.Canonical, node, rows, seal: false, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _borrowing = false;
                }
            }
            catch
            {
                if (counting)
                {
                    await CountedPathsAsync(quietly: true).ConfigureAwait(false);
                }

                throw;
            }

            if (counting)
            {
                await CountedPathsAsync(quietly: false).ConfigureAwait(false);
            }

            if (adopts)
            {
                // The staging takes the transit's context, empty, which is the one reset below.
                Adopt(staging, node);
                context = staging.Context;
            }
        }
        finally
        {
            // Its blocks kept for the rows staged next, which take the same sizes: each block back to the pool and rented
            // again, through the budget each way, took 8 % of a merge's writer at degree 14. Given back all the same while
            // the work the writer is part of does not hold what the writer holds (KeepsBlocks).
            if (KeepsBlocks)
            {
                context.Canonical.ResetKeepingBlocks();
            }
            else
            {
                context.Canonical.Reset();
            }
        }
    }

    /// <summary>
    /// The context small batches and a merge's runs wait in, what it holds of their rows in order, their rows and their
    /// bytes; and once it goes through, the node its rows were concatenated into (<see cref="Assembled"/>), -1 before.
    /// </summary>
    private sealed class Staging(ScanContext context)
    {
        // Exchanged with the transit's, empty, when the transit adopts the block it assembled (Adopt).
        internal ScanContext Context = context;
        internal readonly List<StagedPart> Parts = [];
        internal int Rows;
        internal long Bytes;
        internal int Assembled = -1;

        /// <summary>The number its first run kept in a merge's input took in the merge's ledger, -1 while it keeps none.</summary>
        internal long FirstRun = -1;

        /// <summary>
        /// Whether its one part is rows its caller lends, cut where they lie, which the caller keeps until the block's emissions
        /// land (<see cref="WriteInBlocksAsync"/>): assembled where they lie rather than copied.
        /// </summary>
        internal bool Lent;

        /// <summary>
        /// Whether its block, lent, was assembled as records over its caller's buffers alone, with nothing decoded into its own
        /// arena: rows of it that wait in transit may be held over the same buffers (<see cref="Hold"/>).
        /// </summary>
        internal bool BorrowsOnly;

        /// <summary>The unit that assembles its block, kept from one block to the next.</summary>
        internal AssemblyUnit? Assembly;

        /// <summary>The flight on the writer's line that sends its block through; null off the line.</summary>
        internal Flight? Flight;

        /// <summary>Whether its block on the line is assembled, under the line's lock.</summary>
        internal bool Ready;

        // The parts' nodes in order, for their concatenation, kept from one block to the next: made with the first block of
        // several parts, none for a writer whose blocks lie where its caller's rows do. A writer makes four to six stagings,
        // as its flights come and go, and a kilobyte each made up front moved what a write on four lanes allocated by two.
        internal int[] Order = [];

        // The windows of a merge's input batches its runs are copied in (Windowed), each run's window by its part, the window
        // of each batch, and where each node of the arena its parts name starts once concatenated: kept from one block to the
        // next, made with the first run of a merge's input it holds, none for a writer whose rows are its own.
        internal List<RunWindow>? Windows;
        internal int[] RunWindows = [];
        internal Dictionary<(CanonicalArena, int), int>? WindowOf;
        internal Dictionary<int, int>? NodeStarts;

        /// <summary>Whether its parts name rows of the windows they were copied in, which its block gathers (<see cref="Gathered"/>).</summary>
        internal bool Gathers;

        // The row of its nodes' concatenation each of its rows comes from, kept from one block to the next.
        internal int[] Picks = [];
    }

    /// <summary>Seals the whole blocks waiting in transit into a chunk, whatever their bytes.</summary>
    private async ValueTask SealAsync(CancellationToken cancellationToken)
    {
        await UnstageAsync(cancellationToken).ConfigureAwait(false);
        if (_rowBlock > 0 && _pendingRows >= _rowBlock)
        {
            await EmitBlockAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Folds one batch into the open block of every column, closing blocks as it crosses them: a
    /// batch that straddles a boundary is cut there and its leftover continues the next block.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder))]
    private async ValueTask IngestAsync(CanonicalArena arena, int rootIndex)
    {
        CanonicalNode root = arena.GetNode(rootIndex);
        if (_isTabular)
        {
            for (int field = 0; field < _fieldCount; field++)
            {
                _fieldNodes[field] = root.GetFieldIndex(field);
            }
        }
        else
        {
            _fieldNodes[0] = rootIndex;
        }

        int rows = root.Length;
        _counted = TakeCounted();
        try
        {
            _indexes?.PrepareCounts(_counted, arena, _fieldNodes, rows);
            if (_isTabular)
            {
                FeedPaths(arena, _fieldNodes, rows);
            }

            await IngestRowsAsync(arena, rows).ConfigureAwait(false);

            // Once every column's builders took the batch: the distinct values the columns of few values keep of the wide ones.
            _indexes?.AttachCounts(_counted, rows);
        }
        finally
        {
            if (_counted is { } counted)
            {
                _counted = null;
                SpareCounted(counted);
            }
        }
    }

    // What the batch being ingested holds for the counts beside its columns: its measures, its wide columns' hashes; null for a
    // file that keeps no counts, and between two batches.
    private CountedRows? _counted;

    /// <summary>Folds the batch's <paramref name="rows"/> into the open block of every column and feeds the indexes, crossing the blocks.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder))]
    private async ValueTask IngestRowsAsync(CanonicalArena arena, int rows)
    {
        if (_blockRows == 0)
        {
            // The batch is the block: repartitioning is off, so batches are the pruning unit.
            for (int field = 0; field < _fieldCount; field++)
            {
                _columns[field].Accumulate(arena, _fieldNodes[field], 0, rows);
            }

            FeedIndexes(arena, 0, rows);
            CloseBlock();
            return;
        }

        // A builder that reads several columns at a block close ingests on one thread with them, the
        // file's first block too; past it, a builder that reads its own column alone is fed on the
        // thread that ingests that column (IndexWriter.FeedsAcross). A file of one column ingests on
        // its caller's thread: its two or three accumulators gained nothing spread (a million log
        // lines at eight lanes, 436 ms against 437 on one), and a helper that ends after the caller
        // moves the write onto its own thread, half the batches (8 ms of 448).
        if ((_indexes is null or { AsksNothing: true } || _indexes.FeedsAcross) && rows >= Math.Min(_blockRows, AcrossRows) && _fieldCount > 1 && Fan is { } fan)
        {
            await IngestAcrossAsync(fan, arena, rows).ConfigureAwait(false);
            return;
        }

        int offset = 0;
        while (offset < rows)
        {
            int take = Math.Min(_blockRows - _blockFilled, rows - offset);
            for (int field = 0; field < _fieldCount; field++)
            {
                _columns[field].Accumulate(arena, _fieldNodes[field], offset, take);
            }

            FeedIndexes(arena, offset, take);
            offset += take;
            _blockFilled += take;
            if (_blockFilled == _blockRows)
            {
                CloseBlock();
            }
        }
    }

    /// <summary>
    /// <see cref="IngestAsync"/> on the writer's threads: every column's statistics, and apart from them
    /// the bounds and the distinct table of a column that keeps them, each over the whole batch and
    /// closing its own blocks. What an accumulator holds is its own, so each ends as the ingest on
    /// one thread leaves it.
    /// </summary>
    /// <remarks>
    /// An item is an accumulator, its field above three bits of
    /// <see cref="ColumnWriter.IngestParts"/>, and the batch and its rows travel with the fan. A
    /// column's index builders are an item of their own, its field above three bits of zero, which
    /// feeds them the batch block by block as the ingest on one thread does.
    /// </remarks>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder))]
    private async ValueTask IngestAcrossAsync(CrewPiece fan, CanonicalArena arena, int rows)
    {
        _ingestGathered = _gatherInIngest;
        Flight flight = _across ??= new Flight();
        flight.Take(arena, _fieldNodes, rows, _blockFilled, _counted);
        try
        {
            if (_indexes is { AsksNothing: false, Streams: true } indexes && KeysApart(indexes) is int groups and > 0)
            {
                await IngestKeysApartAsync(fan, indexes, flight, groups).ConfigureAwait(false);
            }
            else
            {
                int count = ItemsOf(fan, flight);
                await fan.RunAsync(this, count, flight).ConfigureAwait(false);
            }
        }
        finally
        {
            flight.Land();
        }

        _blockFilled = (_blockFilled + rows) % _blockRows;
        BatchesIngestedAcross++;
    }

    /// <summary>An item that feeds a variant column's keys apart, its field in the low twenty bits and its part above them.</summary>
    private const int KeysItem = 1 << 30;

    /// <summary>The groups the keys of the variant columns are written in apart, all columns together; 0 for none.</summary>
    private int KeysApart(IndexWriter indexes)
    {
        int groups = 0;
        for (int field = 0; field < _fieldCount; field++)
        {
            groups += indexes.KeyGroups(field);
        }

        return groups;
    }

    /// <summary>
    /// <see cref="IngestAcrossAsync"/> for a batch whose variant columns' keys are fed apart, in two turns of the fan. The first
    /// takes the columns' statistics, and each such column's rows read once for all its keys (<see cref="IndexWriter.ReadKeys"/>);
    /// the second, the columns' index builders, and each group of keys written from that read and its builders fed
    /// (<see cref="IndexWriter.FeedKeys"/>), a group on each lane. A log's hundreds of keys, fed on the one thread that
    /// ingested their column, held every block of a merge of log records at fourteen lanes.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder))]
    private async ValueTask IngestKeysApartAsync(CrewPiece fan, IndexWriter indexes, Flight flight, int groups)
    {
        try
        {
            // The longest items first, the keys' reads and the columns' gatherings, so that the shortest fill in behind them.
            // The columns' own index builders go in this first turn too, the variant columns' without their keys: the second
            // turn holds the groups of keys alone, which wait for their column's read. With the builders in the second, each
            // block waited for the slowest of them twice (2026-11-17).
            Span<int> items = fan.Items((_fieldCount * 7) + 1);
            int count = 0;
            for (int field = 0; field < _fieldCount; field++)
            {
                if (indexes.KeyGroups(field) > 0)
                {
                    flight.PassOf(indexes, field);
                    items[count++] = KeysItem | field;
                }
            }

            count = GatherItems(items, count);
            count += IngestItems(flight.Arena, flight.FieldNodes, items[count..]);
            count = FeedItems(items, count);
            flight.KeysApart = true;
            await fan.RunAsync(this, count, flight).ConfigureAwait(false);
            items = fan.Items(groups);
            count = 0;
            for (int field = 0; field < _fieldCount; field++)
            {
                for (int group = 0; group < indexes.KeyGroups(field); group++)
                {
                    items[count++] = KeysItem | ((group + 1) << 20) | field;
                }
            }

            await fan.RunAsync(this, count, flight).ConfigureAwait(false);
            BatchesKeysApart++;
        }
        finally
        {
            for (int field = 0; field < _fieldCount; field++)
            {
                if (indexes.KeyGroups(field) > 0)
                {
                    flight.PassOf(indexes, field).End();
                }
            }
        }
    }

    /// <summary>The items of an ingest across <paramref name="fan"/>'s threads, laid in its room: how many there are.</summary>
    private int ItemsOf(CrewPiece fan, Flight flight)
    {
        Span<int> items = fan.Items((_fieldCount * 5) + 1);
        int count = GatherItems(items, 0);
        count += IngestItems(flight.Arena, flight.FieldNodes, items[count..]);
        return FeedItems(items, count);
    }

    /// <summary>After the <paramref name="count"/> items of <paramref name="items"/>, one that gathers each column when the ingest gathers them (<see cref="IngestThenEmitAsync"/>); how many items there are then.</summary>
    private int GatherItems(Span<int> items, int count)
    {
        if (_gatherInIngest)
        {
            for (int field = 0; field < _fieldCount; field++)
            {
                items[count++] = GatherItem | field;
            }
        }

        return count;
    }

    /// <summary>
    /// After the <paramref name="count"/> accumulators of <paramref name="items"/>, an item for the index builders of
    /// each column that feeds some, its field above three bits of zero; how many items there are then.
    /// </summary>
    private int FeedItems(Span<int> items, int count)
    {
        if (_indexes is { AsksNothing: false, Streams: true } indexes)
        {
            for (int field = 0; field < _fieldCount; field++)
            {
                if (indexes.Feeds(field))
                {
                    items[count++] = field << 3;
                }
            }

            // The composite keys, together an item past the columns'.
            if (indexes.FeedsKeys)
            {
                items[count++] = _fieldCount << 3;
            }
        }

        return count;
    }

    /// <summary>
    /// The items of an ingest across the writer's threads, written into <paramref name="items"/>: an
    /// item an accumulator, its field above three bits of <see cref="ColumnWriter.IngestParts"/>, the
    /// bounds and the distinct table of a column that keeps them apart from its statistics.
    /// </summary>
    /// <returns>How many items there are.</returns>
    private int IngestItems(CanonicalArena arena, ReadOnlySpan<int> fieldNodes, Span<int> items)
    {
        int count = 0;
        for (int field = 0; field < _fieldCount; field++)
        {
            ColumnWriter.IngestParts apart = _columns[field].Apart(arena.GetNode(fieldNodes[field]).Kind);
            items[count++] = (field << 3) | (int)(ColumnWriter.IngestParts.All & ~apart);
            if ((apart & ColumnWriter.IngestParts.Bounds) != 0)
            {
                items[count++] = (field << 3) | (int)ColumnWriter.IngestParts.Bounds;
            }

            if ((apart & ColumnWriter.IngestParts.Table) != 0)
            {
                items[count++] = (field << 3) | (int)ColumnWriter.IngestParts.Table;
            }
        }

        return count;
    }

    /// <summary>Runs one accumulator of <see cref="IngestAcrossAsync"/> over the batch, block by block, or one column's index builders.</summary>
    void IPieceWork.Run(CrewPiece fan, int item) => RunItem((Flight)fan.State!, fan.Item(item));

    /// <summary>Runs ingest item <paramref name="entry"/> of <paramref name="flight"/>: an accumulator over the batch, block by block, a column's index builders, a gathering or a part of the keys fed apart.</summary>
    private void RunItem(Flight flight, int entry)
    {
        int rows = flight.Rows;
        if ((entry & GatherItem) != 0)
        {
            int column = entry & 0xF_FFFF;
            Gather(column, _gathering![column]!, flight.Arena, flight.FieldNodes[column], rows, ChunkBlocks(rows, _blockRows));
            return;
        }

        if ((entry & KeysItem) != 0)
        {
            int field = entry & 0xF_FFFF;
            int part = (entry >> 20) & 0x3FF;
            IndexWriter indexes = _indexes!;
            IndexWriter.KeyPass pass = flight.Keys[field]!;
            if (part == 0)
            {
                indexes.ReadKeys(field, pass, flight.Arena, flight.FieldNodes[field], rows, flight.Filled, _blockRows);
            }
            else
            {
                indexes.FeedKeys(field, part - 1, pass, rows, flight.Filled, _blockRows, KeepsBlocks);
            }

            return;
        }

        if ((entry & 7) == 0)
        {
            FeedPart(entry >> 3, flight.Arena, flight.FieldNodes, rows, flight.Filled, flight.Counted, flight.KeysApart);
            return;
        }

        int accumulated = entry >> 3;
        IngestPart(accumulated, (ColumnWriter.IngestParts)(entry & 7), flight.Arena, flight.FieldNodes[accumulated], rows, flight.Filled);
    }

    /// <summary>
    /// Feeds column <paramref name="field"/>'s index builders the batch's <paramref name="rows"/> of <paramref name="arena"/>,
    /// whose columns' nodes are <paramref name="fieldNodes"/>, block by block, closing each block as it fills, from
    /// <paramref name="filled"/> rows of the open block; past the columns, the composite keys'. The counts read
    /// <paramref name="counted"/> beside the column; a variant column whose keys are fed apart in groups
    /// (<paramref name="keysApart"/>) leaves them out.
    /// </summary>
    private void FeedPart(int field, CanonicalArena arena, ReadOnlySpan<int> fieldNodes, int rows, int filled, CountedRows? counted, bool keysApart)
    {
        IndexWriter indexes = _indexes!;
        bool keys = field == _fieldCount;
        int node = keys ? -1 : fieldNodes[field];

        // A variant column whose keys go apart feeds its own builders alone.
        bool apart = !keys && keysApart && indexes.KeyGroups(field) > 0;
        for (int offset = 0; offset < rows;)
        {
            int take = Math.Min(_blockRows - filled, rows - offset);
            if (keys)
            {
                indexes.AccumulateKeys(arena, fieldNodes, offset, take);
            }
            else
            {
                indexes.Accumulate(field, arena, node, offset, take, keys: !apart, counted);
            }

            offset += take;
            filled += take;
            if (filled == _blockRows)
            {
                if (keys)
                {
                    indexes.CloseKeysBlock();
                }
                else
                {
                    indexes.CloseBlock(field, keys: !apart);
                }

                filled = 0;
            }
        }
    }

    /// <summary>
    /// Runs accumulator <paramref name="parts"/> of column <paramref name="field"/>, node <paramref name="node"/> of
    /// <paramref name="arena"/>, over the batch's <paramref name="rows"/>, block by block, from <paramref name="filled"/> rows
    /// of the open block.
    /// </summary>
    private void IngestPart(int field, ColumnWriter.IngestParts parts, CanonicalArena arena, int node, int rows, int filled)
    {
        ColumnWriter column = _columns[field];
        for (int offset = 0; offset < rows;)
        {
            int take = Math.Min(_blockRows - filled, rows - offset);
            column.Accumulate(arena, node, offset, take, parts);
            offset += take;
            filled += take;
            if (filled == _blockRows)
            {
                column.CloseBlock(parts);
                filled = 0;
            }
        }
    }

    /// <summary>
    /// Feeds the rows of <paramref name="rootIndex"/> to every column's distinct table only, with
    /// the field resolution <see cref="IngestAsync"/> makes.
    /// </summary>
    private void Reprobe(CanonicalArena arena, int rootIndex)
    {
        CanonicalNode root = arena.GetNode(rootIndex);
        int rows = root.Length;
        for (int field = 0; field < _fieldCount; field++)
        {
            // A column still gathering kept its table, which has seen these rows already.
            if (_gathering?[field] is { Rows: > 0 })
            {
                continue;
            }

            int node = _isTabular ? root.GetFieldIndex(field) : rootIndex;
            _columns[field].Reprobe(arena, node, 0, rows);
        }
    }

    /// <summary>Hands the same rows to the index builders, right after the statistics pass.</summary>
    private void FeedIndexes(CanonicalArena arena, int start, int count)
    {
        if (_indexes is not { Streams: true } indexes)
        {
            return;
        }

        for (int field = 0; field < _fieldCount; field++)
        {
            indexes.Accumulate(field, arena, _fieldNodes[field], start, count, counted: _counted);
        }

        indexes.AccumulateKeys(arena, _fieldNodes, start, count);
        indexes.AccumulateNested(arena, _fieldNodes, start, count);
    }

    /// <summary>Seals the open block of every column.</summary>
    private void CloseBlock()
    {
        for (int field = 0; field < _fieldCount; field++)
        {
            _columns[field].CloseBlock();
        }

        _indexes?.CloseBlock(_columns);
        _blockFilled = 0;
    }

    /// <summary>
    /// Writes every index payload the builders have closed, between data chunks, as regions no
    /// layout references and no footer lists.
    /// </summary>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <param name="judged">
    /// Whether the budget has already ruled on these payloads. True only on the completion path,
    /// which judges over the whole file before it flushes; between chunks the budget is asked here.
    /// </param>
    private async ValueTask FlushIndexesAsync(CancellationToken cancellationToken, bool judged = false)
    {
        if (_indexes is not { HasPending: true } indexes)
        {
            return;
        }

        // Between chunks the budget is asked first, and holds the payloads back when it cannot yet
        // answer. The completion path has already judged by the time it flushes, so it says so.
        if (!judged && !indexes.TryOpenFlush(_sink.Position))
        {
            return;
        }

        while (indexes.TryTakePayload(Blobs, _arrayEncodings, out ArrayBlobWriter.BlobLease blob, out PendingPayload? payload))
        {
            using (blob)
            {
                long before = _sink.Position;
                long aligned = await PadAsync(cancellationToken).ConfigureAwait(false);
                await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(blob.Memory, cancellationToken)).ConfigureAwait(false);
                IndexSegment segment = IndexSegment.Of(
                    aligned, blob.Memory.Span, (byte)VortexLimits.MaxAlignmentExponent);
                indexes.Placed(payload!, segment, _sink.Position - before, _sink.Position);
            }
        }
    }

    /// <summary>
    /// Writes the payloads <paramref name="builder"/> has queued, now, past the data: what a builder the budget never gives
    /// up, a required one or one the caller spared, hands over as it makes them, so that a run as large as its file's
    /// identifiers never waits whole in memory for the flush after the data.
    /// </summary>
    private async ValueTask StreamPayloadsAsync(IndexBuilder builder, CancellationToken cancellationToken)
    {
        IndexWriter indexes = _indexes!;
        while (indexes.TryTakePayloadOf(builder, Blobs, _arrayEncodings, out ArrayBlobWriter.BlobLease blob, out PendingPayload? payload))
        {
            using (blob)
            {
                long before = _sink.Position;
                long aligned = await PadAsync(cancellationToken).ConfigureAwait(false);
                await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(blob.Memory, cancellationToken)).ConfigureAwait(false);
                IndexSegment segment = IndexSegment.Of(
                    aligned, blob.Memory.Span, (byte)VortexLimits.MaxAlignmentExponent);
                indexes.Placed(payload!, segment, _sink.Position - before, _sink.Position);
            }
        }
    }

    /// <summary>The rows of the granules a reader reads a part of a chunk by: the block, in a file that carries its table of contents.</summary>
    private int GranuleReadRows => _carriesContents ? _blockRows : 0;

    /// <summary>
    /// The workspace every blob is assembled in, one after the other: a column's chunk, a zone map,
    /// an index payload.
    /// </summary>
    private ArrayBlobWriter.Workspace Blobs => _blobs ??= new ArrayBlobWriter.Workspace
    {
        FrameRows = _rowBlock, GranuleRows = GranuleReadRows, SizeFirst = _sizeFirst, ZstdLevel = _zstdLevel, Account = Account,
        Probes = _probes,
    };

    /// <summary>The writer's threads, or null when it has one.</summary>
    private CrewPiece? Fan => _lanes > 1 ? _fan ??= CrewPiece.Rent(Crew, _lanes) : null;

    /// <summary>
    /// The writer's crew, made with the first work that uses it (<see cref="_crew"/>), its loops under the write's activity
    /// when something listens: what they run is the activity's.
    /// </summary>
    private LaneCrew Crew => _crew ??= new LaneCrew(_budget, Math.Max(0, _lanes - 1), VortexTelemetry.Within(_activity));

    /// <summary>The arena the pending rows live in, created on first use.</summary>
    private CanonicalArena Transit()
    {
        // A detached scan context: the writer needs the arena and decode plumbing CanonicalConcat
        // and CanonicalSlice take, and has no file to scan. The second one is taken only when a
        // block actually splits.
        _transit ??= new ScanContext?[2];
        return (_transit[_current] ??= TransitContexts.Rent(Account)).Canonical;
    }

    /// <summary>
    /// Emits whole multiples of <see cref="_rowBlock"/> rows and carries the remainder forward.
    /// </summary>
    private async ValueTask EmitBlockAsync(CancellationToken cancellationToken)
    {
        ScanContext from = _transit![_current]!;
        long blocks = _pendingRows / _rowBlock;
        int emit = checked((int)(blocks * _rowBlock));
        int total = checked((int)_pendingRows);

        // The emissions of the chunks cut from these rows read them through records of their own, and keep the transit's
        // buffers until they are done: the writer lets go of it then, and the next rows go into another (EndSharing).
        if (emit == total)
        {
            int all = _pending.Count == 1
                ? _pending[0]
                : CanonicalConcat.Concat(
                    from.Decode, _schema, total,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_pending));
            _sharingFrom = from;
            try
            {
                await EmitWholeBlocksAsync(from.Canonical, all, emit, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                EndSharing(from);
            }

            ResetTransit();
            return;
        }

        // A carry outlives the call that lent its rows: what is held over a caller's buffers is copied first.
        OwnBorrowed();

        // What is carried is cut from one batch, never from the concatenation: a slice keeps the
        // whole of what it was cut from for the forms that share storage, so carrying a slice of
        // the concatenated block would drag every byte already emitted and grow without bound. The
        // boundary falls inside at most one pending batch; everything before it goes out whole,
        // that one is cut in two, and the carry is its tail plus the whole batches that follow.
        int consumed = 0;
        int split = 0;
        while (split < _pending.Count)
        {
            int rows = from.Canonical.GetNode(_pending[split]).Length;
            if (consumed + rows > emit)
            {
                break;
            }

            consumed += rows;
            split++;
        }

        int straddleTail = -1;
        int going = split;
        if (consumed < emit)
        {
            int straddle = _pending[split];
            int take = emit - consumed;
            int rows = from.Canonical.GetNode(straddle).Length;
            _pending[split] = CanonicalSlice.Slice(from.Decode, straddle, 0, take);
            straddleTail = CanonicalSlice.Slice(from.Decode, straddle, take, rows - take);
            going = split + 1;
        }

        int head = going == 1
            ? _pending[0]
            : CanonicalConcat.Concat(
                from.Decode, _schema, emit,
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_pending)[..going]);
        _sharingFrom = from;
        try
        {
            await EmitWholeBlocksAsync(from.Canonical, head, emit, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            EndSharing(from);
            throw;
        }

        // The remainder moves to the other arena before this one is reset, because a slice is a
        // view onto the storage the reset would hand back.
        // Placed end to end there, as the rows of the next chunk that join them will be.
        ScanContext to = _transit[_current ^ 1] ??= TransitContexts.Rent(Account);
        int carrying = (int)Math.Min(Array.MaxLength, total - emit + (_staging?.Rows ?? 0) + (long)Math.Max(_rowBlock, 0));
        _carry.Clear();
        if (straddleTail >= 0)
        {
            _carry.Add(to.Canonical.CopyFrom(from.Canonical, straddleTail, placeRows: carrying));
        }

        for (int i = going; i < _pending.Count; i++)
        {
            _carry.Add(to.Canonical.CopyFrom(from.Canonical, _pending[i], placeRows: carrying));
        }

        long carriedBytes = 0;
        for (int i = 0; i < _carry.Count; i++)
        {
            carriedBytes += to.Canonical.ByteSize(_carry[i]);
        }

        // The tail is probed again, into the tables the emission just reset: these rows were probed
        // under the chunk that has gone out, and in the chunk they open they are new. Only the
        // tables see them again; their statistics belong to the still-open block.
        for (int i = 0; i < _carry.Count; i++)
        {
            Reprobe(to.Canonical, _carry[i]);
        }

        if (!EndSharing(from))
        {
            from.Canonical.Reset();
        }

        _pending.Clear();
        _pending.AddRange(_carry);
        _pendingRows = total - emit;
        _pendingBytes = carriedBytes;
        _current ^= 1;
    }

    /// <summary>Drops every pending row and frees the transit arena's storage.</summary>
    private void ResetTransit()
    {
        // Let go of when the emissions of its rows read it still (EndSharing): the next rows go into another.
        _transit![_current]?.Canonical.Reset();
        _pending.Clear();
        _borrowedPending.Clear();
        _pendingRows = 0;
        _pendingBytes = 0;
    }

    /// <summary>
    /// How many blocks a chunk of <paramref name="rows"/> rows covers, rounding up because the
    /// file's last chunk may end inside a block. The index builders replay chunk sizes through this
    /// same rule.
    /// </summary>
    /// <param name="rows">The chunk's rows.</param>
    /// <param name="blockRows">Rows per block, or 0 with repartitioning off.</param>
    internal static int ChunkBlocks(long rows, int blockRows) =>
        blockRows > 0 ? checked((int)((rows + blockRows - 1) / blockRows)) : 1;

    /// <summary>Writes one chunk of every column from <paramref name="arena"/>.</summary>
    private async ValueTask EmitChunkAsync(
        CanonicalArena arena, int rootIndex, long rows, CancellationToken cancellationToken)
    {
        int blocks = ChunkBlocks(rows, _blockRows);
        if (!_gatheredInIngest)
        {
            Over();
        }

        // Every column's chunk due leaves for an emission of its own once the file holds an encoding id; before, on this
        // thread, which interns the file's first. A column that would gather past int.MaxValue rows writes what it holds
        // first, as the loop below does it: a chunk that would make one do so is written on this thread.
        if (EmitsApart && (_gatheredInIngest || !GatheringOverflows(rows)))
        {
            await EmitApartAsync(arena, rootIndex, rows, blocks, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            for (int field = 0; field < _fieldCount; field++)
            {
                int node = _isTabular ? arena.GetNode(rootIndex).GetFieldIndex(field) : rootIndex;

                // A chunk cut from a batch shares that batch's list elements whole, and what the blob
                // writer is handed is what lands in the file: the calls below must see the narrowed
                // node, or the zone map would summarise rows the segment has dropped.
                if (_mayShareChildren)
                {
                    node = ChunkCompactor.Compact(arena, node);
                }

                if (_gathering?[field] is { } gathering)
                {
                    // Its per-block summaries and its distinct table stay until its own chunk goes out:
                    // they are that chunk's, and the table runs over all of its rows.
                    if (gathering.Rows + rows > int.MaxValue)
                    {
                        await EmitGatheredAsync(field, gathering, cancellationToken).ConfigureAwait(false);
                    }

                    Gather(field, gathering, arena, node, rows, blocks);
                    if (DueOrOver(gathering) && EmitsApart)
                    {
                        await LandEmissionsAsync(field, cancellationToken, keep: EmissionDepth - 1).ConfigureAwait(false);

                        // The chunk's nodes are copied into one as it leaves, what the column gathered once more: lent
                        // first, the chunks in emission ending while there is no room for it.
                        await RoomAsync(CopiedLeaving(gathering)).ConfigureAwait(false);
                        StartEmission(Detach(field, gathering, raised: _memory.Raise(CopiedLeaving(gathering))));
                    }
                    else if (DueOrOver(gathering))
                    {
                        await EmitGatheredAsync(field, gathering, cancellationToken).ConfigureAwait(false);
                    }

                    continue;
                }

                await EmitColumnChunkAsync(field, arena, node, rows, _emittedBlocks, blocks, cancellationToken).ConfigureAwait(false);
            }
        }

        // The chunks of every column that gathers end together once the group's rows are in: where a reader cuts the
        // rows between lanes without a chunk two of them read.
        if (_groupRows > 0 && (_groupTaken += rows) >= _groupRows)
        {
            _groupTaken = 0;
            await EmitGatheredAsync(cancellationToken).ConfigureAwait(false);
        }

        await CloseChunkAsync(rows, blocks, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes a chunk whose columns are written: its rows and blocks counted, its indexes closed and flushed.</summary>
    private async ValueTask CloseChunkAsync(long rows, int blocks, CancellationToken cancellationToken)
    {
        // The chunk's locating runs close with it and go out right behind it, and the builders are
        // judged before anything is written, so one `Auto` gives up on leaves no dead weight.
        if (_indexes is not null)
        {
            await _indexes.CloseChunkAsync(_emittedBlocks, blocks, _rowCount, rows, cancellationToken).ConfigureAwait(false);
        }

        _indexes?.Judge();
        _emittedBlocks += blocks;
        _chunkRows.Add(rows);
        _rowCount += rows;
        await FlushIndexesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes node <paramref name="node"/> of <paramref name="arena"/> as one chunk of column
    /// <paramref name="field"/>: <paramref name="rows"/> rows, <paramref name="blocks"/> blocks from
    /// <paramref name="firstBlock"/>; the node holds the column's codes already when <paramref name="coded"/>.
    /// </summary>
    private async ValueTask EmitColumnChunkAsync(
        int field, CanonicalArena arena, int node, long rows, int firstBlock, int blocks, CancellationToken cancellationToken, bool coded = false,
        bool keeps = false)
    {
        // A shredded variant's chunk is written as its residual and its typed columns, which the
        // statistics of its rows as they came do not describe.
        ChunkStats stats = default;
        ChunkBlockBounds? bounds = null;
        VariantShredding? plan = _shredding?[field];
        if (plan is not null)
        {
            bounds = BoundsFor(field);
        }
        else if (Codes(field))
        {
            // The chunk's codes, which the statistics of its values do not describe; gathered as codes already.
            node = coded ? node : Coded(field, arena, node);
        }
        else
        {
            stats = ChunkStatsOf(field, arena, node, rows, firstBlock, blocks, keeps);
        }

        ArrayBlobWriter.Workspace blobs = Blobs;
        ArrayBlobWriter.BlobLease blob;
        blobs.ColumnLevel = ZstdLevelOf(field);
        try
        {
            if (plan is not null && Fan is { } fan)
            {
                // Its leaves written apart on the writer's lanes, then grafted: the bytes of the blob written in one go.
                VariantShredder.Shredding shredding = blobs.Shredding(plan);
                shredding.Take(arena, node, bounds);
                blob = await WriteLeavesAsync(shredding, field, blobs, _arrayEncodings, fan).ConfigureAwait(false);
            }
            else
            {
                blob = plan is not null
                    ? VariantShredder.Write(blobs, arena, node, plan, bounds, _arrayEncodings, _compress)
                    : ArrayBlobWriter.Write(blobs, arena, node, _arrayEncodings, _compress, stats);
            }
        }
        finally
        {
            blobs.ColumnLevel = 0;
        }

        await WriteColumnBlobAsync(field, blob, firstBlock, blocks, cancellationToken, bounds).ConfigureAwait(false);
    }

    /// <summary>
    /// The shredded keys an index policy may index, each in the class its typed column holds: the
    /// primitive keys of each variant column <paramref name="shredding"/> names, top-level or nested in its objects, a
    /// nested one under the name its keys give it (<see cref="Compute.VariantFieldExpr.KeyName"/>); null for none.
    /// </summary>
    private static List<(int Field, string Key, Types.Variants.PathClass Class)>? IndexedKeys(
        DType schema, IReadOnlyDictionary<string, VariantShredding>? shredding)
    {
        List<(int, string, Types.Variants.PathClass)>? keys = null;
        foreach (KeyValuePair<string, VariantShredding> column in shredding ?? ImmutableDictionary<string, VariantShredding>.Empty)
        {
            int field = schema.Kind == DTypeKind.Struct ? schema.IndexOfField(column.Key) : -1;
            if (field < 0 || column.Value.Kind != VariantShreddingKind.Object)
            {
                continue;
            }

            foreach (ShreddedKey key in column.Value.Keys)
            {
                Collect(field, key, [], ref keys);
            }
        }

        return keys;

        // A primitive key, or those an object's key holds, under the name the keys it steps through give it.
        static void Collect(int field, ShreddedKey key, Compute.VariantStep[] above, ref List<(int, string, Types.Variants.PathClass)>? keys)
        {
            Compute.VariantStep[] steps = [.. above, Compute.VariantStep.Of(key.Name)];
            if (Compute.VariantFieldExpr.KeyNameOf(steps) is not { } name)
            {
                return;
            }

            if (key.Field.Kind == VariantShreddingKind.Primitive)
            {
                (keys ??= []).Add((field, name, key.Field.Class switch
                {
                    VariantClass.Integer => Types.Variants.PathClass.Integer,
                    VariantClass.Double => Types.Variants.PathClass.Double,
                    VariantClass.Boolean => Types.Variants.PathClass.Boolean,
                    _ => Types.Variants.PathClass.String,
                }));
            }
            else if (key.Field.Kind == VariantShreddingKind.Object)
            {
                foreach (ShreddedKey nested in key.Field.Keys)
                {
                    Collect(field, nested, steps, ref keys);
                }
            }
        }
    }

    /// <summary>
    /// Where a chunk of column <paramref name="field"/> counts its shredded keys block by block, the column's counts
    /// emptied of the chunk before, which the file's statistics took as its blob went out; null when it counts none.
    /// </summary>
    private ChunkBlockBounds? BoundsFor(int field) =>
        _countedKeys?[field] is { } keys
            ? (_chunkBounds![field] ??= new ChunkBlockBounds(keys, _blockRows, _variantTextBound)).Cleared()
            : null;

    /// <summary>
    /// The ingest statistics of column <paramref name="field"/> over the chunk, counted for the
    /// writer's ledger: whether they cover the chunk's rows, and whether its distinct table serves.
    /// </summary>
    private ChunkStats ChunkStatsOf(int field, CanonicalArena arena, int node, long rows, int firstBlock, int blocks, bool keeps = false)
    {
        if (Codes(field))
        {
            return default;
        }

        return Tally(new ChunkStats(_columns[field], firstBlock, blocks, this, keeps), arena, node, rows);
    }

    /// <summary>
    /// Counts <paramref name="stats"/>, a chunk's of <paramref name="rows"/> rows at node <paramref name="node"/> of
    /// <paramref name="arena"/>, for the writer's ledger: whether they cover the chunk's rows, and whether its distinct
    /// table serves.
    /// </summary>
    private ChunkStats Tally(ChunkStats stats, CanonicalArena arena, int node, long rows)
    {
        // The chunk's statistics, computed at ingest over exactly these rows. The chooser checks the
        // row count against the node it is given and measures the column again when they disagree,
        // so a mismatch costs a pass and never a wrong plan.
        if (stats.Stats.Rows != rows)
        {
            Atomic.Increment(ref _chunksWithoutStatistics);
        }

        // A table plan memory turned off was never expected to serve, and is not a fallback; a
        // table that was running and cannot answer is.
        if (DistinctTable.Serves(arena.GetNode(node).Kind) && stats.TableExpected)
        {
            if (stats.TableServes(checked((int)rows)))
            {
                Atomic.Increment(ref _chunksFromTable);
            }
            else
            {
                Atomic.Increment(ref _chunksWithoutTable);
            }
        }

        return stats;
    }

    /// <summary>
    /// Writes a column chunk's blob as the column's next segment, then lets go of the blob and of
    /// what the column kept for the chunk, unless it was let go as the chunk left for an emission of its own
    /// (<paramref name="released"/>).
    /// </summary>
    private async ValueTask WriteColumnBlobAsync(
        int field, ArrayBlobWriter.BlobLease blob, int firstBlock, int blocks, CancellationToken cancellationToken, ChunkBlockBounds? bounds = null,
        bool released = false)
    {
        // The chunk's shredded keys, block by block, in the file's blocks.
        if (bounds is not null)
        {
            ((_blockStats ??= new VariantBlockStats.Builder?[_fieldCount])[field] ??= new VariantBlockStats.Builder(
                [.. Array.ConvertAll(_countedKeys![field]!, static key => (key.Key, key.Class))])).Add(firstBlock, bounds);
        }

        using (blob)
        {
            if (Codes(field))
            {
                // The column's values, right before its first chunk.
                await WriteDictionaryAsync(field, cancellationToken).ConfigureAwait(false);
                _written[field].Add(nameof(EncodingHint.Dictionary));
            }
            else
            {
                _written[field].Add(WrittenAs.Of(blob.Memory.Span, _arrayEncodings.Ids, _isTabular ? _schema.GetField(field) : _schema));
            }

            // A tree that declares no buffer, a sequence's, is the chunk whole: inlined in the flat's
            // metadata as well, it spares a read of the chunk its segment, which keeps the blob for
            // a reader that ignores the field. A reader older than the editions of 2026 refuses a
            // flat layout any metadata at all.
            if (_target >= VortexEdition.Core20260800)
            {
                ReadOnlySpan<byte> tree = Arrays.Metadata.FlatLayoutMetadata.BufferlessTree(blob.Memory.Span);
                if (!tree.IsEmpty)
                {
                    _flatMetadata.AddTree(field, _columnSegments[field].Count, tree);
                }
            }

            if (_geometry is { } geometry)
            {
                // The chunk's tree, and where its granules start in its buffers of variable length, while its blob is in hand.
                long rows = _columns[field].Chunk(firstBlock, blocks).Rows;
                ChunkGeometryBuilder builder = _geometryBuilder ??= new ChunkGeometryBuilder();
                ChunkGeometry chunk = builder.Of(blob.Memory.Span, _arrayEncodings.Ids, ChunkType(field), checked((int)rows), _blockRows);
                geometry[field].Add(chunk);

                // What a read of any part of it reads whole, which a planner prices each chunk a part of the column touches by.
                _wholeBytes![field] += builder.WholeOf(chunk, _arrayEncodings.Ids, ChunkType(field), checked((int)rows), _blockRows);

                // What its values cost the processor: a code a row gathered through the column's dictionary, or what its tree holds.
                Span<long> units = _classUnits.AsSpan(field * ChunkClasses.Count, ChunkClasses.Count);
                if (Codes(field))
                {
                    units[(int)IO.EncodingClass.Medium] += rows;
                }
                else
                {
                    ChunkClasses.Add(blob.Memory.Span, _arrayEncodings.Ids, _isTabular ? _schema.GetField(field) : _schema, rows, units);
                }
            }

            int segment = await WriteSegmentAsync(blob, cancellationToken).ConfigureAwait(false);
            if (_pathMaps?[field] is { } map)
            {
                // Each key's range is its bytes, toward the share Auto gives the indexes of the paths.
                map.Add(blob.Memory.Span, Segments[segment].Offset, _columnSegments[field].Count);
                for (int key = 0; key < map.Keys.Count; key++)
                {
                    _indexes?.AddVariantKeyBytes(field, map.Keys[key], map.LastBytes[key]);
                }
            }

            _columnSegments[field].Add(segment);
            uint length = Segments[segment].Length;
            _indexes?.AddColumnBytes(field, length);
            _gathering?[field]?.Measured(length);

            // What a reader holds of the chunk open: its bytes, as the block they are read in holds them, and what it decodes
            // whole of them. The texts its rows name there are in no batch of them; and a batch of a shredded variant's rows
            // holds what its typed columns and its values decode to beside the rows put back together.
            _columns[field].Opens(ArrayBlobWriter.Held(length) + blob.Whole);
            if (blob.PastNamed != 0)
            {
                Atomic.Add(ref _decodedBytes, blob.PastNamed);
            }
        }

        // The compact summaries stay -- the zone map wants them at completion -- and only the sized
        // buffers go back to the pool.
        if (!released)
        {
            _columns[field].ReleaseChunk(firstBlock, blocks);
        }
    }

    /// <summary>
    /// Whether a block of <paramref name="rows"/> rows that makes a whole chunk on the writer's line copies its columns in with
    /// what each gathers in its own items, rather than in a pass of the chunk's emission: a column gathers, and the chunk's
    /// emission takes the columns that gather apart (<see cref="EmitApartAsync"/>), the only one that finds them gathered.
    /// </summary>
    /// <remarks>
    /// The pass of the emission copied the columns side by side on the lanes while the writer's owner waited, and the next
    /// block waited for the owner: of the 1.48 ms each of the 6 328 blocks of a consolidation of metric records took through
    /// the line at degree 14, 0.28 ms (2026-11-18).
    /// </remarks>
    private bool GathersOnLine(int rows) => _gathering is not null && EmitsApart && !GatheringOverflows(rows);

    /// <summary>Whether a column that gathers would hold more than <see cref="int.MaxValue"/> rows with <paramref name="rows"/> more.</summary>
    private bool GatheringOverflows(long rows)
    {
        if (_gathering is not { } gathering)
        {
            return false;
        }

        for (int field = 0; field < gathering.Length; field++)
        {
            if (gathering[field] is { } column && column.Rows + rows > int.MaxValue)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Copies column <paramref name="field"/>'s share of one of the file's chunks in with the rows it gathers: its codes,
    /// for a column written against an object dictionary, rather than its values, which a merge's writer gathered as text
    /// up to sixteen times a chunk's target, 482 MiB of a job's 691 over metric records.
    /// </summary>
    /// <remarks>
    /// The blocks of the file before the rows are <paramref name="firstBlock"/>, or the writer's count now for -1: a flight cut
    /// column by column passes its own, which the flights before it counted in their order, the owner counting them as it
    /// emits them.
    /// </remarks>
    /// <param name="field">The column.</param>
    /// <param name="gathering">What the column gathers.</param>
    /// <param name="arena">The arena of the rows.</param>
    /// <param name="node">The column's node of the rows.</param>
    /// <param name="rows">The rows.</param>
    /// <param name="blocks">The blocks the rows make.</param>
    /// <param name="firstBlock">The blocks of the file before the rows, -1 for the writer's count now.</param>
    /// <param name="thin">Whether a shredded column gathers the rows thin, its chain having taken them.</param>
    /// <param name="hollow">
    /// The flight whose block the rows are, when it holds the column's values not put back together and the column gathers
    /// them whole all the same, its chain not taking them: they are put back in the gathering's arena by what the flight
    /// took of them, the block's arena being read by the flight's other items, then copied as any values.
    /// </param>
    private void Gather(
        int field, Gathering gathering, CanonicalArena arena, int node, long rows, int blocks, int firstBlock = -1, bool thin = false,
        Flight? hollow = null)
    {
        CanonicalArena into = (gathering.Context ??= TransitContexts.Rent(Account)).Canonical;
        if (gathering.Rows == 0)
        {
            gathering.FirstBlock = firstBlock >= 0 ? firstBlock : _emittedBlocks;
        }

        // A column gathered as codes is cut where its values would have been: its target counts the values' bytes, so that
        // its chunks hold the rows they held, and what it holds, its codes, is what counts toward the writer's ceiling. The
        // values' bytes are those the rows name: a merge's staged rows view a text that repeats the row before's once.
        // Gathered, the copy holds each row's bytes, which the encoders size the chunk by, and a repeat views the copy of the
        // row before: given views of their own, the repeats of a consolidation of metric records' gathered texts, 104 M rows,
        // were each compared byte by byte by the chunk's search for runs (2026-11-18).
        // A shredded column gathers thin the rows its chain took on the line, their values left out, their emission reading
        // the metadata and the validity alone: gathered whole, a consolidation of metric records' shredded columns held
        // 27.3 GiB over the job, their values half of it and their rows' metadata, the same bytes row after row, the other
        // half; thin, 1.8 GiB (2026-11-18).
        bool coded = _dictionaries?[field] is not null;
        bool shredded = !coded && _shredding?[field] is not null;
        int owned = coded
            ? _dictionaries![field]!.CodeInto(arena, node, into, _codesTypes![field])
            : thin && shredded ? Thin(into, arena, node)
            : hollow is not null ? into.CopyFrom(into, PutBackInto(into, hollow, field), viewRepeats: true)
            : into.CopyFrom(arena, node, viewRepeats: true);
        if (hollow is not null && _line is { } line)
        {
            Interlocked.Increment(ref line.ColumnsPutBackApart);
        }

        gathering.Nodes.Add(owned);
        if (thin && shredded)
        {
            gathering.ThinNodes = gathering.Nodes.Count;
        }

        // What it holds counts as a whole copy holds it, gathered thin or not, so that the writer's ceiling decides the same
        // at any degree: a writer on one lane has no line, and gathers its shredded columns whole.
        long named = coded || shredded ? arena.NamedBytes(node) : 0;
        long held = shredded ? named : into.ByteSize(owned);
        gathering.Rows += rows;
        gathering.Blocks += blocks;
        gathering.Bytes += coded ? named : held;
        gathering.Held += held;
        Atomic.Add(ref _gatheredHeld, held);
    }

    /// <summary>
    /// Variant node <paramref name="node"/> of <paramref name="arena"/> copied thin into <paramref name="into"/>: its rows'
    /// metadata, each run of rows' bytes kept once, and validity, its values a constant of no bytes, for rows a shredded
    /// column's chain took on the line, of which the emission reads nothing else
    /// (<see cref="VariantShredder.Shredding.Settle"/>, which writes the metadata from a copy of each row's bytes). The same
    /// arena for both, the node is thinned where it lies, its metadata and validity shared.
    /// </summary>
    private static int Thin(CanonicalArena into, CanonicalArena arena, int node)
    {
        // Read before anything is added: the additions may move the records.
        CanonicalNode variant = arena.GetNode(node);
        DType dtype = variant.DType;
        int length = variant.Length;
        Validity validity = variant.Validity;
        int metadata = variant.GetFieldIndex(0);
        DType values = arena.GetNode(variant.GetFieldIndex(1)).DType;
        if (!ReferenceEquals(into, arena))
        {
            if (validity.Kind == ValidityKind.Bitmap)
            {
                validity = Validity.Bitmap(into.CopyFrom(arena, validity.CanonicalNodeIndex));
            }

            // Standing for a copy of each row's bytes, as a column gathered whole holds them, so that its leaf is the same.
            metadata = into.CopyFrom(arena, metadata, shareRepeats: true);
            if (into.GetNode(metadata).Kind == CanonicalKind.VarBinView)
            {
                into.StandFor(metadata, into.NamedDataBytes(metadata));
            }
        }

        int none = into.AddConstant(values, length, Validity.FromNullability(values.Nullability), []);
        return into.AddStruct(dtype, length, validity, [metadata, none]);
    }


    /// <summary>
    /// Writes what column <paramref name="field"/> has gathered as one chunk of its own, after its chunks in emission: cut by
    /// its target, or by an end of rows when not <paramref name="due"/> (<see cref="Gathering.Measures"/>).
    /// </summary>
    private async ValueTask EmitGatheredAsync(int field, Gathering gathering, CancellationToken cancellationToken, bool due = true)
    {
        await LandEmissionsAsync(field, cancellationToken).ConfigureAwait(false);

        // Rows gathered thin are emitted with what the chain took of them, which only a chunk emitted apart takes: a writer
        // with a line emits apart.
        if (gathering.ThinNodes > 0)
        {
            StartEmission(Detach(field, gathering, due));
            await LandEmissionsAsync(field, cancellationToken).ConfigureAwait(false);
            return;
        }

        ScanContext context = gathering.Context!;
        int rows = checked((int)gathering.Rows);

        // A column written against an object dictionary gathered its codes, of the codes' type.
        int node = gathering.Nodes.Count == 1
            ? gathering.Nodes[0]
            : CanonicalConcat.Concat(
                context.Decode, ChunkType(field), rows,
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(gathering.Nodes));
        int firstBlock = gathering.FirstBlock;
        int blocks = gathering.Blocks;
        gathering.Nodes.Clear();
        gathering.Rows = 0;
        gathering.Generation++;
        bool measures = gathering.Measures(due);
        gathering.Cut = measures ? gathering.Bytes : 0;
        Atomic.Add(ref _gatheredHeld, -gathering.Held);
        gathering.Held = 0;
        gathering.Bytes = 0;
        gathering.Blocks = 0;
        try
        {
            await EmitColumnChunkAsync(field, context.Canonical, node, rows, firstBlock, blocks, cancellationToken, coded: Codes(field), keeps: !measures).ConfigureAwait(false);
            gathering.ChunkRows.Add(rows);
        }
        finally
        {
            context.Canonical.Reset();
        }
    }

    /// <summary>Writes what every column with a target of its own has gathered, at a flush, the end of a group of rows or the completion.</summary>
    private async ValueTask EmitGatheredAsync(CancellationToken cancellationToken)
    {
        // The chunks in emission go out before what the columns hold, in the columns' order: those of the columns chunked
        // with the file too, which a flush and the completion write.
        await LandEmissionsAsync(cancellationToken).ConfigureAwait(false);
        if (_gathering is not { } gathering)
        {
            return;
        }

        // What each column holds emitted at once, each by a task of its own, then written in the columns' order.
        if (EmitsApart)
        {
            for (int field = 0; field < gathering.Length; field++)
            {
                if (gathering[field] is { Rows: > 0 } column)
                {
                    // Every column leaves at once only while there is room for them: otherwise those that left
                    // before end first, and the columns are compressed a few at a time, written in their order all the same.
                    await RoomAsync(CopiedLeaving(column)).ConfigureAwait(false);
                    StartEmission(Detach(field, column, due: false, raised: _memory.Raise(CopiedLeaving(column))));
                }
            }

            await LandEmissionsAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            for (int field = 0; field < gathering.Length; field++)
            {
                if (gathering[field] is { Rows: > 0 } column)
                {
                    await EmitGatheredAsync(field, column, cancellationToken, due: false).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// The canonical bytes a column that gathers to encoded bytes (<see cref="VortexWriteOptions.GatheredChunkBytes"/>)
    /// holds at most, in its targets: what a job's memory counts its writer's columns at.
    /// </summary>
    internal const int MostGatheredPerTarget = 16;

    /// <summary>The rows a column with a chunk target of its own holds until they reach it, and the chunks it has written.</summary>
    private sealed class Gathering(long target)
    {
        /// <summary>
        /// The share of its canonical bytes a column's first chunk is guessed to encode to, before one has: a column of
        /// codes or of narrow integers takes less, and its next chunks gather more.
        /// </summary>
        internal const double FirstRate = 0.25;

        /// <summary>
        /// The least share a column is taken to encode to: past <see cref="MostGatheredPerTarget"/> times its target in
        /// canonical bytes, it holds no more, which bounds what a writer holds of a column that compresses better still.
        /// </summary>
        private const double LeastRate = 1.0 / MostGatheredPerTarget;

        internal readonly long Target = target;
        internal readonly List<int> Nodes = [];
        internal readonly AppendList<long> ChunkRows = new();
        internal ScanContext? Context;
        internal long Rows;
        internal long Bytes;
        internal int FirstBlock;
        internal int Blocks;

        /// <summary>The chunks it began, counted as it lets one go: what the rows a line took block by block were taken for (<see cref="ShredChain"/>).</summary>
        internal long Generation;

        /// <summary>
        /// The bytes it holds: its values' as <see cref="Bytes"/> counts them, its codes' for a column gathered as codes, or
        /// the rows' metadata and validity alone for a shredded column's rows gathered thin (<see cref="ThinNodes"/>).
        /// </summary>
        internal long Held;

        /// <summary>
        /// Its nodes up to the last gathered thin, 0 for none: a shredded column's rows its chain took on the line, of which
        /// it keeps the metadata and the validity alone (<see cref="Thin"/>), every one within the rows the chain hands over.
        /// </summary>
        internal int ThinNodes;

        /// <summary>Whether the target counts encoded bytes, at <see cref="Rate"/>, rather than canonical ones.</summary>
        internal bool IsEncoded { get; private init; }

        /// <summary>
        /// The share of its canonical bytes the column's last chunk encoded to, as measured and one at most, by which its
        /// chunk is due (<see cref="Due"/>). Before its first chunk, <see cref="FirstRate"/> for a target in encoded bytes,
        /// and 1 for a target in canonical bytes, which no rate enters.
        /// </summary>
        internal double Rate { get; private set; } = 1;

        /// <summary>The canonical bytes of the chunk being written, which its segment measures the rate against; 0 when none is.</summary>
        internal long Cut;

        /// <summary>
        /// Whether what the column holds is a chunk: its target reached, in encoded bytes when it counts them, at its last
        /// rate held between <see cref="LeastRate"/> and one, so that a column that encodes better still holds no more.
        /// </summary>
        internal bool Due => (IsEncoded ? Bytes * Math.Max(Rate, LeastRate) : Bytes) >= Target;

        /// <summary>A column gathering to <paramref name="bytes"/> encoded bytes a chunk.</summary>
        internal static Gathering Encoded(long bytes) => new Gathering(bytes) { IsEncoded = true, Rate = FirstRate };

        /// <summary>
        /// Whether the chunk the column lets go of now measures its rate: one cut by its target (<paramref name="due"/>), or
        /// by the writer's ceiling, does; one an end of a group of rows, a flush or the completion cuts does when it holds
        /// half a chunk at least, as its rate counts it, or when the column's target counts canonical bytes, which only a
        /// chunk measures.
        /// </summary>
        /// <remarks>
        /// A chunk of a few hundred rows encodes to several times what its rows do in a chunk of its size, its tree and its
        /// headers a fixed cost, and a column of integers of 19 bits wrote one of 256 rows as they were, 8.5 bytes a row:
        /// taken as its rate, it cut the column's next chunks at 512 rows, which were written as they were too, and the
        /// column wrote 8.25 bytes a row to the object's end where it wrote 2.4 before (2026-11-21).
        /// </remarks>
        internal bool Measures(bool due) => due || !IsEncoded || Bytes * Math.Max(Rate, LeastRate) * 2 >= Target;

        /// <summary>
        /// Takes the rate the chunk just written encoded to, <paramref name="encoded"/> bytes of its <see cref="Cut"/>, one
        /// at most: a chunk of a few rows encodes to several times its bytes, its tree and its headers a fixed cost, which
        /// the rows the column takes next do not pay again in proportion.
        /// </summary>
        internal void Measured(long encoded)
        {
            if (Cut > 0)
            {
                Rate = Math.Min(1, (double)encoded / Cut);
            }

            Cut = 0;
        }
    }

    /// <summary>
    /// Writes the last chunk, then the zone maps, statistics, indexes, layout, footer, postscript
    /// and EOF marker, and finishes the file.
    /// </summary>
    /// <param name="tailArena">The arena of the last rows, which the caller keeps; null when there are none.</param>
    /// <param name="tailRoot">
    /// The last rows' node: written where they lie when nothing waits in transit, behind the
    /// waiting rows otherwise.
    /// </param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <exception cref="VortexException">An index the policy marked required was not built.</exception>
    private async ValueTask CompleteCoreAsync(CanonicalArena? tailArena, int tailRoot, CancellationToken cancellationToken)
    {
        // A file with no batches still has to start with the magic.
        await StartAsync(cancellationToken).ConfigureAwait(false);

        // A writer that takes its rows a block at a time ends the chunk of its whole blocks before its last rows, short of a
        // block, which then make the last chunk alone, as a sealed write's did: every chunk before the last is whole blocks,
        // which a scan cuts at the zones. Folded into one last chunk, its rows cut evenly crossed the zones, and no block of
        // the file settled by its zone maps. Not an append, which reads the file's last chunk and writes it again when the
        // file ends inside a block: written apart there, an appended file's counts through its indexes came short of its
        // rows' (AppendTests).
        if (_blocksExactly && _append is null)
        {
            await LandAsync().ConfigureAwait(false);
            if (_pendingRows >= _rowBlock)
            {
                await EmitBlockAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await UnstageAsync(cancellationToken, ends: true).ConfigureAwait(false);

        bool direct = false;
        int tailRows = tailArena is null ? 0 : tailArena.GetNode(tailRoot).Length;
        if (tailRows > 0)
        {
            RequireMatchingSchema(tailArena!.GetNode(tailRoot).DType);

            // The last rows' paths counted as every call's are: a census that missed them writes no directory, as a builder's
            // rows past its last whole block left a writer's of seventy thousand rows without one.
            if (_census is not null && CountPaths(tailArena, tailRoot, tailRows))
            {
                await CountedPathsAsync(quietly: false).ConfigureAwait(false);
            }

            await IngestAsync(tailArena, tailRoot).ConfigureAwait(false);
            direct = _pending.Count == 0;
            if (!direct)
            {
                Hold(tailArena, tailRoot);
            }
        }

        // The trailing block is closed before the last chunk goes out: that chunk covers this
        // block, and emission reads the closed blocks for the chooser's statistics. Closing it here
        // rather than at ingest is also what makes a short last zone mean the file ended, never the
        // batch ended.
        if (_blockFilled > 0)
        {
            CloseBlock();
        }

        // The last chunk goes out whatever its size: the row-block multiple and the byte target are
        // conditions on the chunks before the last one.
        if (direct)
        {
            await EmitChunkAsync(tailArena!, tailRoot, tailRows, cancellationToken).ConfigureAwait(false);
        }
        else if (_pendingRows > 0)
        {
            ScanContext from = _transit![_current]!;
            int total = checked((int)_pendingRows);
            int whole = _pending.Count == 1
                ? _pending[0]
                : CanonicalConcat.Concat(
                    from.Decode, _schema, total,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_pending));
            _sharingFrom = from;
            try
            {
                await EmitChunkAsync(from.Canonical, whole, total, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                EndSharing(from);
            }

            ResetTransit();
        }

        await EmitGatheredAsync(cancellationToken).ConfigureAwait(false);

        // The values of a column written against an object dictionary went out before its first chunk; those of a column
        // no chunk was written of, after the data.
        await WriteDictionariesAsync(cancellationToken).ConfigureAwait(false);

        // The last runs, after the last data segment and before the zone maps: the generation the
        // end of the data left open, and the file-level filter.
        long dataEnd = _sink.Position;

        // The indexes' regions written among the data count with the indexes.
        long interleaved = _indexes?.FileBytes ?? 0;
        if (_indexes is not null)
        {
            await _indexes.EndOfDataAsync(cancellationToken).ConfigureAwait(false);
        }

        _indexes?.Judge();
        _indexes?.SettleBudget(dataEnd - interleaved);
        await FlushIndexesAsync(cancellationToken, judged: true).ConfigureAwait(false);
        _indexes?.Close(_columns, _chunkRows, _blockRows, dataEnd - interleaved);

        // Before any byte of the tail: a file missing an index its policy required is not completed.
        if (_indexes?.MissingRequired() is { } missing)
        {
            throw new VortexException(
                $"The {missing.Kind} index on '{missing.Column}' is required and was not built: {missing.Reason}. The file is not completed.");
        }

        // The columns' sheets and counts, then a long run's fence pages, which name the regions just written, then where the
        // chunks of a file with a table of contents lie, for a reader that opens no footer.
        if (_indexes is { } closed)
        {
            // What each column holds, for a question on a value the file lacks, which passes it unopened; and each column's
            // counts, for a question on that column alone, which reads no row of the file. Right after the data,
            // read alone through the table of contents, they lie between none of the structures a scan reads together, and
            // no read of those bridges them. A file too small for a reader to ask its sheets before it keeps neither.
            List<(int Field, IndexSegment Region)> sheets = [];
            List<(int Field, IndexSegment Region)> counts = [];
            List<(int Field, int[] Measures, bool LeavesOut)> carried = [];
            List<(int Field, IndexSegment Region)> sketches = [];
            List<(int Field, IndexSegment Region)> stated = [];
            long[] listed = [];
            long[] single = [];
            List<(int Field, IndexSegment Region)> histogrammed = [];
            List<(int Field, IndexSegment Region)> locates = [];
            List<(int Field, string Key, Types.Variants.PathClass Class, IndexSegment Region)> pathLocates = [];
            List<(int Field, string Key, Types.Variants.PathClass Class, IndexSegment Region)> pathStats = [];
            List<long> pathSingle = [];
            bool keepsSheets = _sheetBytes is { } least && _sink.Position >= least;
            for (int field = 0; keepsSheets && field < _fieldCount; field++)
            {
                if (closed.SheetOf(field)?.Finish() is { } sheet)
                {
                    sheets.Add((field, await closed.AddColumnRegionAsync(
                        _sink, IndexKinds.ColumnSheet, field, sheet, _rowCount, _blockRows, cancellationToken).ConfigureAwait(false)));
                }
            }

            if (keepsSheets)
            {
                closed.FitCounts(dataEnd - interleaved);
            }

            for (int field = 0; keepsSheets && field < _fieldCount; field++)
            {
                // A column's counts, then their sketches, which a question of quantiles reads with them in one request.
                if (closed.CountsOf(field)?.Finish() is { } counted)
                {
                    counts.Add((field, await closed.AddColumnRegionAsync(
                        _sink, IndexKinds.ColumnCounts, field, counted.Counts, _rowCount, _blockRows, cancellationToken).ConfigureAwait(false)));
                    carried.Add((field, counted.Measures, counted.LeavesOut));
                    if (counted.Sketches is { } sketched)
                    {
                        sketches.Add((field, await closed.AddColumnRegionAsync(
                            _sink, IndexKinds.ColumnSketches, field, sketched, _rowCount, _blockRows, cancellationToken).ConfigureAwait(false)));
                    }
                }
            }

            // The paths of the declared list columns, by emitter, a region each on its first list, which a group by prefixes of
            // one emitter reads in place of the rows.
            foreach (PathCountsBuilder pathBuilder in _paths ?? [])
            {
                if (pathBuilder.Finish() is { } paths)
                {
                    await closed.AddColumnRegionAsync(_sink, IndexKinds.PathCounts, pathBuilder.Field, paths, _rowCount, _blockRows, cancellationToken).ConfigureAwait(false);
                }
            }

            // Each column's statistics over the granules, which a question reads to answer them without their rows, side by side
            // for a question of sums to read in one request, then the measures' histograms, which a quantile reads with them;
            // which a file's table of contents names beside the counts; as its sheets and counts, kept only by a file large
            // enough for a reader to ask them before it, which a smaller one reads whole.
            if (_carriesContents && keepsSheets)
            {
                List<(int Field, byte[] Bytes)> histograms = [];
                for (int field = 0; field < _fieldCount; field++)
                {
                    if (closed.GranuleStatsOf(field)?.Finish(_rowCount) is { } finished)
                    {
                        if (finished.ListedRows > 0)
                        {
                            Array.Resize(ref listed, _fieldCount);
                            listed[field] = finished.ListedRows;
                        }

                        if (finished.SingleRows > 0)
                        {
                            Array.Resize(ref single, _fieldCount);
                            single[field] = finished.SingleRows;
                        }

                        stated.Add((field, await closed.AddColumnRegionAsync(
                            _sink, IndexKinds.GranuleStats, field, finished.Statistics, _rowCount, _blockRows, cancellationToken).ConfigureAwait(false)));
                        if (finished.Histograms is { } histogram)
                        {
                            histograms.Add((field, histogram));
                        }
                    }
                }

                foreach ((int field, byte[] histogram) in histograms)
                {
                    histogrammed.Add((field, await closed.AddColumnRegionAsync(
                        _sink, IndexKinds.GranuleHistograms, field, histogram, _rowCount, _blockRows, cancellationToken).ConfigureAwait(false)));
                }

                // Where each value of each column lies, granule by granule, which a filter on a value reads before its granules.
                for (int field = 0; field < _fieldCount; field++)
                {
                    if (closed.LocateOf(field)?.Finish(_rowCount, _blockRows) is { } lying)
                    {
                        if (_located is { } handed)
                        {
                            await handed(field, lying, cancellationToken).ConfigureAwait(false);
                        }

                        locates.Add((field, await closed.AddColumnRegionAsync(
                            _sink, IndexKinds.ColumnLocate, field, lying, _rowCount, _blockRows, cancellationToken).ConfigureAwait(false)));
                    }
                }

                // Where each value of each shredded key read in its class lies, a slot of the index writer each (spec E, 3.3),
                // and its statistics over the granules.
                for (int slot = _fieldCount; slot < closed.Slots; slot++)
                {
                    if (closed.VariantOf(slot) is { } path && closed.LocateOf(slot)?.Finish(_rowCount, _blockRows) is { } lying)
                    {
                        pathLocates.Add((path.Field, path.Key, path.Class, await closed.AddColumnRegionAsync(
                            _sink, IndexKinds.ColumnLocate, slot, lying, _rowCount, _blockRows, cancellationToken).ConfigureAwait(false)));
                    }

                    if (closed.VariantOf(slot) is { } keyed && closed.GranuleStatsOf(slot)?.Finish(_rowCount) is { } finished)
                    {
                        pathStats.Add((keyed.Field, keyed.Key, keyed.Class, await closed.AddColumnRegionAsync(
                            _sink, IndexKinds.GranuleStats, slot, finished.Statistics, _rowCount, _blockRows, cancellationToken).ConfigureAwait(false)));
                        pathSingle.Add(finished.SingleRows);
                    }
                }
            }

            await closed.WriteFencePagesAsync(_sink, cancellationToken).ConfigureAwait(false);
            SliceChunks? chunks = null;
            IndexSegment[] chunkDirectories = [];
            IndexSegment[] marks = [];
            ColumnDictionary?[] dictionaries = Dictionaries();
            ChunkPaging? paging = null;
            IndexSegment? keyIndex = null;
            IndexSegment? keyPages = null;
            List<(int Component, IndexSegment Region, long SingleRows)> keyRuns = [];
            if (_carriesContents)
            {
                // The key's sparse index over the file's granules: its pages, when they do not ride in its table, then the
                // table, which the table of contents names and the directory's entry holds.
                if (_keyIndex is { } declaredKeys && _rowCount > 0)
                {
                    (byte[] table, byte[] pages) = GranuleKeys.Build(
                        _blockRows, _rowCount, declaredKeys.Components, declaredKeys.Keys, declaredKeys.LastKey);
                    if (declaredKeys.Unpadded is { } unpadded)
                    {
                        (byte[] Table, byte[] Pages) coded = GranuleKeys.Build(
                            _blockRows, _rowCount, declaredKeys.Components, unpadded.Keys, unpadded.LastKey, coding: KeyCoding.UnpaddedTexts);
                        if (coded.Table.Length + coded.Pages.Length < table.Length + pages.Length)
                        {
                            (table, pages) = coded;
                        }
                    }

                    if (pages.Length > 0)
                    {
                        keyPages = IndexSegment.Of(_sink.Position, pages, 0);
                        await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(pages, cancellationToken)).ConfigureAwait(false);
                    }

                    keyIndex = IndexSegment.Of(_sink.Position, table, 0);
                    await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(table, cancellationToken)).ConfigureAwait(false);
                    closed.AddKeyIndex(table, keyPages, _rowCount, _blockRows);
                }

                // Beside it, the values of its components that are functions of a column, granule by granule.
                foreach ((int component, byte[] region, long ones) in _rowCount > 0 ? _keyRuns ?? [] : [])
                {
                    keyRuns.Add((component, IndexSegment.Of(_sink.Position, region, 0), ones));
                    await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(region, cancellationToken)).ConfigureAwait(false);
                }

                // The columns of more than a page of chunks, which start at the same rows, lay their directories in pages,
                // the first row of each page the table of contents' once.
                chunks = ChunkDirectory();
                (int[] Columns, long[] PageRows)? paged = chunks.Paging(_chunkPageEntries);
                chunkDirectories = await closed.AddSliceChunksAsync(
                    _sink, chunks, paged?.Columns ?? [], _chunkPageEntries, _rowCount, _blockRows, cancellationToken).ConfigureAwait(false);
                paging = paged is { } laid
                    ? new ChunkPaging(_chunkPageEntries, chunks.Columns[laid.Columns[0]].Length, laid.PageRows, laid.Columns)
                    : null;

                // Each column's geometry beside where its chunks lie, when every chunk's was collected. A file of one granule
                // may leave it out: a read of a part of it reads it whole.
                if (_geometry is { } geometry && Array.TrueForAll(geometry, static column => column.Count > 0)
                    && chunks.Columns.Count == geometry.Length
                    && (_marksOfOneGranule || _rowCount > Math.Min(_blockRows, Compute.ZoneColumn.LoneZoneRows)))
                {
                    ColumnMarks[] columns = new ColumnMarks[geometry.Length];
                    for (int field = 0; field < columns.Length; field++)
                    {
                        columns[field] = new ColumnMarks(
                            _blockRows, geometry[field].Count == chunks.Columns[field].Length ? [.. geometry[field]] : []);
                    }

                    marks = await closed.AddMarksAsync(_sink, columns, dictionaries, _rowCount, _blockRows, cancellationToken).ConfigureAwait(false);
                }
            }

            // Where each shredded key of a variant column lies, for a reader of one key.
            for (int field = 0; field < (_pathMaps?.Length ?? 0); field++)
            {
                if (_pathMaps![field] is { } map)
                {
                    VariantPathMap built = map.Build(_gathering?[field]?.ChunkRows ?? _chunkRows, [.. _arrayEncodings.Ids]);
                    await closed.AddVariantPathsAsync(_sink, field, built, _rowCount, _blockRows, cancellationToken).ConfigureAwait(false);
                }
            }

            // The directories the writer counted as it took the rows, of every row: a census that missed some rows, as an
            // append to a file's tail would, writes none.
            for (int field = 0; field < (_census?.Length ?? 0); field++)
            {
                if (_census![field] is { } census)
                {
                    if (census.Rows == _rowCount)
                    {
                        (_directories ??= new VariantDirectory?[_fieldCount])[field] = VariantDirectory.From(census, _shredding?[field], CensusGroupRows);
                    }

                    census.Release();
                    _census[field] = null;
                }

                foreach (PathCensus? lane in _sliceCensus?[field] ?? [])
                {
                    lane?.Release();
                }
            }

            _sliceCensus = null;

            // Every path and class of a variant column, for a question that refutes the file by them.
            List<(int Field, IndexSegment Region)> pathDirectories = [];
            for (int field = 0; field < (_directories?.Length ?? 0); field++)
            {
                if (_directories![field] is { } paths)
                {
                    if (paths.Rows != _rowCount)
                    {
                        throw new InvalidOperationException(
                            $"The path directory of column {field} counts {paths.Rows} rows of a file of {_rowCount}: it counts each row once.");
                    }

                    pathDirectories.Add((field, await closed.AddVariantDirectoryAsync(
                        _sink, field, paths, _rowCount, _blockRows, dataEnd - interleaved, cancellationToken).ConfigureAwait(false)));
                }
            }

            // The file's table of contents, now that every region it names is written.
            if (_carriesContents)
            {
                _contents = Contents(
                    keyIndex, keyPages, chunks!, chunkDirectories, pathDirectories, paging, sheets, counts, carried, sketches, stated, listed, single, keyRuns, histogrammed, locates, pathLocates, pathStats, pathSingle, closed.ColumnBytes(_isTabular ? _fieldCount : 0), ColumnChunks(), marks, dictionaries);
            }

            // The block statistics of the shredded keys, where they can prune, within what the budget leaves.
            for (int field = 0; field < (_blockStats?.Length ?? 0); field++)
            {
                if (_blockStats![field] is { } blockStats)
                {
                    await closed.AddVariantBlocksAsync(_sink, field, blockStats, _rowCount, _blockRows, dataEnd - interleaved, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        // A nullable root's validity is data, the root struct's first child, written after the columns' chunks.
        await WriteRootValidityAsync(cancellationToken).ConfigureAwait(false);

        long indexStart = _sink.Position;

        // The zones arrays are segments like any other, so they precede the footer recording them.
        await WriteZoneMapsAsync(cancellationToken).ConfigureAwait(false);
        long zoneMapsEnd = _sink.Position;

        // Every FlatBuffer of the tail is built in the one builder the blobs were, idle now, and
        // written from its buffer: each is written before the next one clears it.
        FlatBufferBuilder builder = Blobs.Builder;

        // The file statistics: the merge of every closed block per top-level field. The tail an open reads starts here.
        _sink.KeepTail();
        long statisticsOffset = 0;
        int statisticsLength = 0;
        if (_fileStatistics)
        {
            statisticsOffset = _sink.Position;
            builder.Clear();
            ReadOnlyMemory<byte> statistics = BuildFileStatistics(builder);
            statisticsLength = statistics.Length;
            await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(statistics, cancellationToken)).ConfigureAwait(false);
        }

        // The index directory, last before the footer: one postscript metadata entry, the only
        // carrier a strict reference reader tolerates without being told about it.
        long directoryOffset = _sink.Position;
        List<(IndexEntry Entry, int Start, int Length)>? located = _contents is null ? null : [];
        byte[]? directory = _indexes?.Directory(_rowCount, located: located);
        if (directory is not null)
        {
            await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(directory, cancellationToken)).ConfigureAwait(false);
        }

        // A file's table of contents names the directory too, now that it is written, and the entry of each index
        // that locates a column's values in it, which a lookup reads alone.
        ObjectContents? named = null;
        if (_contents is { } contents)
        {
            named = directory is null
                ? contents
                : contents.Naming(IndexSegment.Of(directoryOffset, directory, 0), Locating(located!, directory, directoryOffset));
            TableOfContents = named.ToBytes();
        }

        long dtypeOffset = _sink.Position;
        builder.Clear();
        ReadOnlyMemory<byte> dtype = builder.FinishMemory(DTypeFlatBuffers.Write(builder, _schema));
        int dtypeLength = dtype.Length;
        await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(dtype, cancellationToken)).ConfigureAwait(false);

        long layoutOffset = _sink.Position;
        builder.Clear();
        ReadOnlyMemory<byte> layout = BuildLayout(builder);
        int layoutLength = layout.Length;
        await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(layout, cancellationToken)).ConfigureAwait(false);

        long footerOffset = _sink.Position;
        builder.Clear();
        ReadOnlyMemory<byte> footer = Footer(
            builder, _arrayEncodings.Ids, _layoutEncodings.Ids, Segments);
        int footerLength = footer.Length;
        await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(footer, cancellationToken)).ConfigureAwait(false);

        // A file that ends within what an open reads first holds its table of contents itself, when its writer is asked
        // to: the read that opens it brings the table, and the entry a dataset keeps of it need not repeat it. The schema
        // is named by its hash there, since the file holds its dtype.
        KeyValuePair<string, ReadOnlyMemory<byte>>[] metadata = _metadata;
        if (_contentsInFile && named is not null && _metadata.Length + 3 <= VortexLimits.MaxMetadataSegments)
        {
            byte[] held = named.ToBytes(schemaByHash: true);
            if (_sink.Position + held.Length + EndSlackBytes <= VortexOpenOptions.DefaultInitialReadBytes)
            {
                metadata = [.. _metadata, new KeyValuePair<string, ReadOnlyMemory<byte>>(ObjectContents.MetadataKey, held)];
                TableInFile = true;
            }
        }

        builder.Clear();
        await WriteEndAsync(
            _sink,
            new PostscriptPlacement(
                dtypeOffset, dtypeLength, layoutOffset, layoutLength, footerOffset, footerLength,
                statisticsOffset, statisticsLength, directoryOffset, directory?.Length ?? 0),
            _identity,
            metadata,
            cancellationToken,
            builder,
            _filePipe is { Durable: true } durable ? durable : null).ConfigureAwait(false);

        await Execution.HeldLane.AwaitAsync(_sink.FinishAsync(cancellationToken)).ConfigureAwait(false);
        await FlushSinkAsync(cancellationToken).ConfigureAwait(false);

        // What an open reads in one request: from the statistics, or the dtype when there are none,
        // to the end, the index directory between them included.
        TailBytes = _sink.Position - (statisticsLength > 0 ? statisticsOffset : dtypeOffset);

        // Runs written between chunks sit inside `dataEnd`, and are moved to the index count.
        long data = dataEnd - interleaved;
        long zoneMaps = zoneMapsEnd - indexStart;
        long indexBytes = interleaved + (indexStart - dataEnd) + (directory?.Length ?? 0);
        long footerBytes = _sink.Position - dtypeOffset;
        _writtenBytes = (data, statisticsLength, zoneMaps, indexBytes, footerBytes);
    }

    /// <summary>What the completed file holds, from the writer's own accounts.</summary>
    /// <remarks>
    /// Each array is filled whole and nothing else holds it, so the report takes it as it is: an
    /// immutable array over it costs no copy and no builder.
    /// </remarks>
    private WriteReport BuildReport()
    {
        int[] chunks = new int[_chunkRows.Count];
        for (int i = 0; i < chunks.Length; i++)
        {
            chunks[i] = checked((int)_chunkRows[i]);
        }

        ImmutableArray<IndexWriteReport> indexes = _indexes is { } writer
            ? [.. writer.Reports]
            : ImmutableArray<IndexWriteReport>.Empty;
        (long data, long statistics, long zoneMaps, long indexBytes, long footer) = _writtenBytes;
        WriteBytes bytes = new WriteBytes(
            Total: data + zoneMaps + statistics + indexBytes + footer,
            Data: data,
            Statistics: statistics,
            ZoneMaps: zoneMaps,
            Indexes: indexBytes,
            Footer: footer);
        return new WriteReport(
            _rowCount, _blockRows, ImmutableCollectionsMarshal.AsImmutableArray(chunks), bytes, ReportColumns(), indexes)
        {
            ColumnChunkRows = ReportColumnChunkRows(),
        };
    }

    private ImmutableArray<ColumnWriteReport> ReportColumns()
    {
        ColumnWriteReport[] reports = new ColumnWriteReport[_fieldCount];
        for (int field = 0; field < _fieldCount; field++)
        {
            ColumnWriter column = _columns[field];
            AppendList<string> written = _written[field];
            string[] chunks = written.Count == 0 ? [] : new string[written.Count];
            for (int chunk = 0; chunk < chunks.Length; chunk++)
            {
                chunks[chunk] = written[chunk];
            }

            reports[field] = new ColumnWriteReport(
                _isTabular ? _schema.GetFieldName(field) : string.Empty, ImmutableCollectionsMarshal.AsImmutableArray(chunks))
            {
                PlansPriced = column.PlansPriced,
                PlansHeld = column.PlansHeld,
            };
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(reports);
    }

    /// <summary>By column, the rows of its own chunks, for the columns that gathered theirs; null when none did.</summary>
    private ImmutableArray<int>[]? ReportColumnChunkRows()
    {
        if (_gathering is not { } gathering)
        {
            return null;
        }

        ImmutableArray<int>[] columns = new ImmutableArray<int>[gathering.Length];
        for (int field = 0; field < gathering.Length; field++)
        {
            if (gathering[field] is not { } column)
            {
                continue;
            }

            int[] chunks = new int[column.ChunkRows.Count];
            for (int chunk = 0; chunk < chunks.Length; chunk++)
            {
                chunks[chunk] = checked((int)column.ChunkRows[chunk]);
            }

            columns[field] = ImmutableCollectionsMarshal.AsImmutableArray(chunks);
        }

        return columns;
    }

    /// <summary>
    /// Builds and writes one zones segment per column, when the chunking allows a zone map at all.
    /// </summary>
    /// <remarks>
    /// A zone map declares one zone length, zone z covering [z * length, (z + 1) * length) with
    /// only the last zone short. Blocks honour that by construction, since they are counted from
    /// row 0 of the file whatever the chunks did; zones therefore need not line up with segments,
    /// and pruning a zone inside a live segment saves decode rather than bytes read.
    /// </remarks>
    private async ValueTask WriteZoneMapsAsync(CancellationToken cancellationToken)
    {
        if (!_zones)
        {
            return;
        }

        // An edition without `vortex.zoned` has nowhere to put a zone map. Omitted rather than
        // approximated with the legacy `vortex.stats`, which the reference falls back to there from
        // 0.93 on and this library's reader takes as structure only: pruning is an optimization, so
        // dropping it costs correctness nothing.
        if (!EditionRegistry.Contains(_target, ComponentKind.Layout, "vortex.zoned"))
        {
            return;
        }

        if (!TryZoneLength(out uint zoneLength))
        {
            return;
        }

        // One zone holds every row: its bounds are the file's, which the statistics written next give. A reader that finds
        // no map takes so few rows for one zone (ZoneColumn.LoneZoneRows).
        if (!_zoneMapsOfOneZone && _fileStatistics && _rowCount <= Math.Min(zoneLength, Compute.ZoneColumn.LoneZoneRows))
        {
            return;
        }

        _zoneSegments = new int[_fieldCount];
        _zoneMetadata = new byte[_fieldCount][];
        ZoneMapWriter.Scratch scratch = ZoneMapWriter.Scratch.Take(Account);
        try
        {
            for (int field = 0; field < _fieldCount; field++)
            {
                _zoneSegments[field] = -1;
                DType column = _isTabular ? _schema.GetField(field) : _schema;
                if (_append is { } append && append.NoZoneMap[field])
                {
                    // An appended column whose old part had no zones: a map over the new part
                    // alone would describe the old rows with invented counts.
                    continue;
                }

                if (!ZoneMapWriter.TryBuild(
                        Blobs, scratch, column, _columns[field].Blocks, _arrayEncodings, zoneLength,
                        out byte[] metadata, out ArrayBlobWriter.BlobLease blob,
                        _columns[field].StringZones, _columns[field].StringBoundBytes))
                {
                    continue;
                }

                using (blob)
                {
                    _zoneMetadata[field] = metadata;
                    _zoneSegments[field] =
                        await WriteSegmentAsync(blob, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            scratch.Give();
        }
    }

    /// <summary>
    /// The one zone length the closed blocks can be described by, if there is one. It can say no
    /// only with repartitioning off, where ragged batches have no single length and a zone map
    /// declaring one anyway would attach every bound to the wrong rows; such a file gets a plain
    /// chunked layout instead.
    /// </summary>
    private bool TryZoneLength(out uint zoneLength)
    {
        zoneLength = 0;
        IReadOnlyList<BlockStats> blocks = _columns[0].Blocks;
        if (blocks.Count == 0)
        {
            return false;
        }

        long first = blocks[0].Rows;
        if (first <= 0 || first > uint.MaxValue)
        {
            return false;
        }

        // Every block but the last must be exactly the zone length; the last may be short.
        for (int i = 0; i < blocks.Count - 1; i++)
        {
            if (blocks[i].Rows != first)
            {
                return false;
            }
        }

        if (blocks[^1].Rows > first)
        {
            return false;
        }

        zoneLength = (uint)first;
        return true;
    }

    /// <summary>Writes the leading <c>VTXF</c> magic, once, before anything else.</summary>
    private async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(Magic, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Pads to the format's widest alignment, writes <paramref name="blob"/>, and records where it
    /// landed. The blob's buffers are placed at their own width relative to its start, so the blob
    /// has to start somewhere satisfying the widest of them.
    /// </summary>
    private async ValueTask<int> WriteSegmentAsync(
        ArrayBlobWriter.BlobLease blob, CancellationToken cancellationToken)
    {
        long aligned = await PadAsync(cancellationToken).ConfigureAwait(false);
        await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(blob.Memory, cancellationToken)).ConfigureAwait(false);

        // blob.Length, never the rented array's: the rental is longer than the blob.
        return AddSegment(new SegmentSpec(
            (ulong)aligned, (uint)blob.Length, (byte)VortexLimits.MaxAlignmentExponent, 0, 0));
    }

    /// <summary>Records where a segment lies and returns its index.</summary>
    private int AddSegment(in SegmentSpec segment)
    {
        Block<SegmentSpec> segments = Segments;
        if (_segmentCount == segments.Capacity)
        {
            Buffers.Blocks.Grow(ref segments, Math.Max(64, _segmentCount * 2));
            _segmentBytes = segments.Bytes;
        }

        _segmentCount++;
        Segments[_segmentCount - 1] = segment;
        return _segmentCount - 1;
    }

    /// <summary>Gives the segment table back to the pool.</summary>
    private void ReleaseSegments()
    {
        Buffers.Blocks.ReturnBytes(_segmentBytes);
        _segmentBytes = null;
    }

    /// <summary>Pads the sink to the format's widest alignment and returns where the next byte lands.</summary>
    private async ValueTask<long> PadAsync(CancellationToken cancellationToken)
    {
        // Short of memory, the chunks written so far go to the file, rather than wait for the caller's flush.
        if (_filePipe is { } pipe && _memory.Lacks(pipe.UnflushedBytes))
        {
            await FlushChunksAsync().ConfigureAwait(false);
        }

        long position = _sink.Position;
        long aligned = (position + VortexLimits.MaxAlignment - 1) & ~((long)VortexLimits.MaxAlignment - 1);
        int padding = (int)(aligned - position);
        if (padding > 0)
        {
            await Execution.HeldLane.AwaitAsync(_sink.WriteAsync(Padding.AsMemory(0, padding), cancellationToken)).ConfigureAwait(false);
        }

        return aligned;
    }

    /// <summary>struct -> per field chunked -> per batch flat, built in <paramref name="builder"/>, whose bytes it lends.</summary>
    private ReadOnlyMemory<byte> BuildLayout(FlatBufferBuilder builder)
    {
        ushort flat = _layoutEncodings.Intern("vortex.flat");
        ushort chunked = _layoutEncodings.Intern("vortex.chunked");
        ushort zoned = 0;
        ushort structural = _isTabular ? _layoutEncodings.Intern("vortex.struct") : (ushort)0;

        // `has_stats_table = false`: the first child is a chunk, not a statistics table.
        Span<byte> chunkedMetadata = stackalloc byte[1];
        int metadataLength = Arrays.Metadata.ChunkedLayoutMetadata.Write(
            new Arrays.Metadata.ChunkedLayoutMetadata(false), chunkedMetadata);

        Span<uint> segmentIds = stackalloc uint[1];
        _flatMetadata.Seal();
        Buffers.Block<int> fieldLayouts = Buffers.Blocks.Rent<int>(Math.Max(_fieldCount, 1));
        Buffers.Block<int> chunks = Buffers.Blocks.Rent<int>(Math.Max(_chunkRows.Count, 1));
        try
        {
            for (int field = 0; field < _fieldCount; field++)
            {
                AppendList<int> segments = _columnSegments[field];
                AppendList<long> chunkRows = _gathering?[field]?.ChunkRows ?? _chunkRows;
                for (int chunk = 0; chunk < segments.Count; chunk++)
                {
                    segmentIds[0] = (uint)segments[chunk];
                    chunks[chunk] = LayoutWriter.Write(
                        builder, flat, (ulong)chunkRows[chunk], _flatMetadata.Take(field, chunk), [], segmentIds);
                }

                int data = LayoutWriter.Write(
                    builder, chunked, (ulong)_rowCount, chunkedMetadata[..metadataLength], chunks.AsSpan(0, segments.Count), []);

                // A column written against an object dictionary: its chunks are the codes, beside its values.
                if (Codes(field))
                {
                    data = DictLayout(builder, field, data, flat);
                }

                fieldLayouts[field] = Zone(builder, field, data, ref zoned);
            }

            // A non-struct root has no struct level: its single chunked layout IS the root. A nullable struct's validity is
            // its first child, before the columns.
            int root;
            if (!_isTabular)
            {
                root = fieldLayouts[0];
            }
            else if (_rootValidity is not null)
            {
                int[] children = new int[_fieldCount + 1];
                children[0] = RootValidityLayout(builder, flat, chunked, chunkedMetadata[..metadataLength]);
                fieldLayouts.AsSpan(0, _fieldCount).CopyTo(children.AsSpan(1));
                root = LayoutWriter.Write(builder, structural, (ulong)_rowCount, default, children, []);
            }
            else
            {
                root = LayoutWriter.Write(
                    builder, structural, (ulong)_rowCount, default, fieldLayouts.AsSpan(0, _fieldCount), []);
            }

            return builder.FinishMemory(root);
        }
        finally
        {
            Buffers.Blocks.Return(fieldLayouts);
            Buffers.Blocks.Return(chunks);
        }
    }

    /// <summary>
    /// Wraps a column's data layout in a <c>vortex.zoned</c> one, when it has a zone map. Child 0
    /// is the data and child 1 is the zones; the wrong order produces a file that decodes the zones
    /// as data and is caught by nothing until a value comes out wrong.
    /// </summary>
    private int Zone(FlatBufferBuilder builder, int field, int data, ref ushort zoned)
    {
        if (_zoneSegments is null || _zoneMetadata is null || _zoneSegments[field] < 0)
        {
            return data;
        }

        if (zoned == 0)
        {
            zoned = _layoutEncodings.Intern("vortex.zoned");
        }

        ushort flat = _layoutEncodings.Intern("vortex.flat");
        Span<uint> segment = stackalloc uint[1];
        segment[0] = (uint)_zoneSegments[field];

        // The zones child's row count is the zone count, which is the closed blocks' count.
        int zoneCount = _columns[field].Blocks.Count;
        int zones = LayoutWriter.Write(builder, flat, (ulong)zoneCount, default, [], segment);

        Span<int> children = stackalloc int[2];
        children[0] = data;
        children[1] = zones;
        return LayoutWriter.Write(
            builder, zoned, (ulong)_rowCount, _zoneMetadata[field], children, []);
    }

    /// <summary>A footer over these encoding tables and segments.</summary>
    internal static byte[] Footer(IReadOnlyList<string> arrays, IReadOnlyList<string> layouts, ReadOnlySpan<SegmentSpec> segments)
    {
        using FlatBufferBuilder builder = new FlatBufferBuilder();
        return Footer(builder, arrays, layouts, segments).ToArray();
    }

    /// <summary>A footer over these encoding tables and segments, built in <paramref name="builder"/>, whose bytes it lends.</summary>
    private static ReadOnlyMemory<byte> Footer(
        FlatBufferBuilder builder, IReadOnlyList<string> arrays, IReadOnlyList<string> layouts, ReadOnlySpan<SegmentSpec> segments)
    {
        Buffers.Block<int> arraySpecs = Buffers.Blocks.Rent<int>(Math.Max(arrays.Count, 1));
        Buffers.Block<int> layoutSpecs = Buffers.Blocks.Rent<int>(Math.Max(layouts.Count, 1));
        try
        {
            CreateStrings(builder, arrays, arraySpecs);
            CreateStrings(builder, layouts, layoutSpecs);
            int table = FooterWriter.Write(
                builder,
                arraySpecs.AsSpan(0, arrays.Count),
                layoutSpecs.AsSpan(0, layouts.Count),
                segments,
                [],
                0);

            return builder.FinishMemory(table);
        }
        finally
        {
            Buffers.Blocks.Return(arraySpecs);
            Buffers.Blocks.Return(layoutSpecs);
        }
    }

    /// <summary>Where the segments a postscript names lie; a length of 0 is an absent segment.</summary>
    internal readonly record struct PostscriptPlacement(
        long DTypeOffset, int DTypeLength, long LayoutOffset, int LayoutLength,
        long FooterOffset, int FooterLength, long StatisticsOffset, int StatisticsLength,
        long DirectoryOffset, int DirectoryLength);

    /// <summary>
    /// Writes the last bytes of every file this library writes: the identity, the postscript and
    /// the EOF record.
    /// </summary>
    /// <param name="sink">The file's sink, positioned right after the footer.</param>
    /// <param name="placement">The segments the postscript names.</param>
    /// <param name="identity">The identity the options pinned, or null for a fresh one.</param>
    /// <param name="metadata">The user metadata, each value a segment the postscript names by its key.</param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <param name="cleared">A builder the caller lends, cleared, for the postscript; one of its own otherwise.</param>
    /// <param name="durable">The durable file under the sink, which is put on the device before the postscript; null for none.</param>
    /// <remarks>
    /// The metadata and the identity go last before the postscript, so the tail every open reads
    /// covers them.
    /// </remarks>
    internal static async ValueTask WriteEndAsync(
        ISegmentSink sink, PostscriptPlacement placement, Guid? identity,
        IReadOnlyList<KeyValuePair<string, ReadOnlyMemory<byte>>> metadata, CancellationToken cancellationToken,
        FlatBufferBuilder? cleared = null, FilePipeWriter? durable = null)
    {
        long[] metadataOffsets = metadata.Count == 0 ? [] : new long[metadata.Count];
        for (int i = 0; i < metadata.Count; i++)
        {
            metadataOffsets[i] = sink.Position;
            await sink.WriteAsync(metadata[i].Value, cancellationToken).ConfigureAwait(false);
        }

        long identityOffset = sink.Position;
        await FileIdentity.WriteAsync(sink, identity, cancellationToken).ConfigureAwait(false);

        // Everything the postscript names is on the device before it: a file system may persist the
        // end of a file before the bytes it points back at.
        if (durable is not null)
        {
            await sink.FlushAsync(cancellationToken).ConfigureAwait(false);
            durable.FlushToDisk();
        }

        int postscriptLength;
        FlatBufferBuilder builder = cleared ?? new FlatBufferBuilder();
        try
        {
            ReadOnlyMemory<byte> postscript = BuildPostscript(builder, placement, identityOffset, metadata, metadataOffsets);
            if (postscript.Length > VortexLimits.MaxPostscriptSize)
            {
                throw new InvalidOperationException(
                    $"The postscript is {postscript.Length} bytes; the format's ceiling is " +
                    $"{VortexLimits.MaxPostscriptSize}. Reduce the schema or the user metadata.");
            }

            postscriptLength = postscript.Length;
            await sink.WriteAsync(postscript, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // A builder the caller lent stays the caller's.
            if (cleared is null)
            {
                builder.Dispose();
            }
        }

        // EOF: u16 version, u16 postscript length, then the magic. Read backwards by every reader.
        Buffers.Block<byte> eof = Buffers.Blocks.Rent<byte>(VortexFileFormat.EofSize);
        try
        {
            BinaryPrimitives.WriteUInt16LittleEndian(eof, (ushort)VortexFileFormat.Version);
            BinaryPrimitives.WriteUInt16LittleEndian(eof.AsSpan(2), (ushort)postscriptLength);
            VortexFileFormat.MagicBytes.CopyTo(eof.AsSpan(VortexFileFormat.EofMagicOffset));
            await sink.WriteAsync(eof.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Buffers.Blocks.Return(eof);
        }
    }

    /// <summary>Builds the postscript in <paramref name="builder"/> and lends its bytes.</summary>
    private static ReadOnlyMemory<byte> BuildPostscript(
        FlatBufferBuilder builder, in PostscriptPlacement placement, long identityOffset,
        IReadOnlyList<KeyValuePair<string, ReadOnlyMemory<byte>>> user, ReadOnlySpan<long> userOffsets)
    {
        // The metadata vector's entries must exist before the postscript table that lists them:
        // the index directory when there is one, the caller's own entries, then the identity,
        // which every file carries.
        int identitySegment = PostscriptWriter.WriteSegment(
            builder, new SegmentSpec((ulong)identityOffset, FileIdentity.Length, 0, 0, 0),
            CompressionScheme.None);
        int identity = PostscriptWriter.WriteMetadata(builder, FileIdentity.MetadataKeyUtf8, identitySegment);
        Span<int> metadata = stackalloc int[VortexLimits.MaxMetadataSegments];
        int entries = 0;
        if (placement.DirectoryLength > 0)
        {
            int segment = PostscriptWriter.WriteSegment(
                builder, new SegmentSpec((ulong)placement.DirectoryOffset, (uint)placement.DirectoryLength, 0, 0, 0),
                CompressionScheme.None);
            metadata[entries++] = PostscriptWriter.WriteMetadata(builder, IndexDirectory.MetadataKeyUtf8, segment);
        }

        for (int i = 0; i < user.Count; i++)
        {
            int segment = PostscriptWriter.WriteSegment(
                builder, new SegmentSpec((ulong)userOffsets[i], checked((uint)user[i].Value.Length), 0, 0, 0),
                CompressionScheme.None);
            metadata[entries++] = PostscriptWriter.WriteMetadata(builder, Encoding.UTF8.GetBytes(user[i].Key), segment);
        }

        metadata[entries++] = identity;

        int dtype = PostscriptWriter.WriteSegment(
            builder, new SegmentSpec((ulong)placement.DTypeOffset, (uint)placement.DTypeLength, 0, 0, 0),
            CompressionScheme.None);
        int layout = PostscriptWriter.WriteSegment(
            builder, new SegmentSpec((ulong)placement.LayoutOffset, (uint)placement.LayoutLength, 0, 0, 0),
            CompressionScheme.None);
        int footer = PostscriptWriter.WriteSegment(
            builder, new SegmentSpec((ulong)placement.FooterOffset, (uint)placement.FooterLength, 0, 0, 0),
            CompressionScheme.None);
        int statistics = placement.StatisticsLength == 0
            ? 0
            : PostscriptWriter.WriteSegment(
                builder, new SegmentSpec((ulong)placement.StatisticsOffset, (uint)placement.StatisticsLength, 0, 0, 0),
                CompressionScheme.None);

        int table = PostscriptWriter.Write(builder, dtype, layout, statistics, footer, metadata[..entries]);
        return builder.FinishMemory(table);
    }

    /// <summary>
    /// The format's <c>FileStatistics</c> table: one <c>ArrayStats</c> per top-level field of
    /// a struct root, one for any other root, each the merge of the column's closed blocks.
    /// </summary>
    /// <remarks>
    /// Only what the pass knows: bounds for the numeric domains the summaries hold, the summed null
    /// count, and the order flags when the pass tracked the column's order. They stay absent
    /// otherwise, because an absent statistic licenses nothing while a wrong one lies. The reader
    /// needs exactly one entry per field.
    /// </remarks>
    private ReadOnlyMemory<byte> BuildFileStatistics(FlatBufferBuilder builder)
    {
        ScalarStore scalars = Blobs.Scalars();
        int fields = _isTabular ? _fieldCount : 1;
        Buffers.Block<int> entries = Buffers.Blocks.Rent<int>(Math.Max(fields, 1));
        int vector;
        try
        {
            for (int field = 0; field < fields; field++)
            {
                ColumnWriter writer = _columns[field];
                BlockStats merged = writer.Chunk(0, writer.Blocks.Count);

                // An extension's blocks are its storage's: a timestamp's bounds are its integers'.
                DType stored = Stored(_isTabular ? _schema.GetField(field) : _schema);

                ArrayStatsValues values = default;
                values.MinPrecision = StatPrecision.Exact;
                values.MaxPrecision = StatPrecision.Exact;
                if (_append is not null)
                {
                    AppendStatistics(field, ref values);
                }
                else if (merged.IsPresent)
                {
                    values.NullCount = (ulong)merged.NullCount;
                    values.IsSorted = merged.IsSorted;
                    values.IsStrictSorted = merged.IsStrictSorted;
                    if (merged.HasBounds && stored.Kind is DTypeKind.Primitive or DTypeKind.Decimal)
                    {
                        values.Min = ScalarProtobuf.SerializeValue(Bound(scalars, stored, merged.Min));
                        values.Max = ScalarProtobuf.SerializeValue(Bound(scalars, stored, merged.Max));
                        values.Sum = merged.HasSum ? SumValue(scalars, stored, merged.Sum) : null;
                    }

                    if (stored.Kind == DTypeKind.Primitive && stored.PType.IsFloat() && !merged.NansUnknown)
                    {
                        values.NanCount = (ulong)merged.NanCount;
                    }
                }

                entries[field] = ArrayWriter.WriteStats(builder, in values);
            }

            vector = builder.CreateOffsetVector(entries.AsSpan(0, fields));
        }
        finally
        {
            Buffers.Blocks.Return(entries);
        }

        builder.StartTable();
        builder.AddOffset(SchemaFieldIds.FileStatisticsFieldStats, vector);
        int table = builder.EndTable();
        return builder.FinishMemory(table);
    }

    /// <summary>The dtype a column's values are stored as, through any extension over it.</summary>
    internal static DType Stored(DType column)
    {
        for (int depth = 0; depth < VortexLimits.MaxDTypeDepth && column.Kind == DTypeKind.Extension; depth++)
        {
            column = column.StorageType;
        }

        return column;
    }

    /// <summary>
    /// A block summary's bound as the scalar the reference writes for the column's type: the
    /// widened integer domain, the float at its own width, and a decimal's unscaled value as its bytes.
    /// </summary>
    private static ScalarValue Bound(ScalarStore scalars, DType type, FilterLiteral bound)
    {
        if (type.Kind == DTypeKind.Decimal)
        {
            return Unscaled(scalars, type.Precision, bound.SignedValue);
        }

        PType ptype = type.PType;
        if (ptype.IsSignedInteger())
        {
            return scalars.Int64(bound.SignedValue);
        }

        if (ptype.IsUnsignedInteger())
        {
            return scalars.UInt64(bound.UnsignedValue);
        }

        return ptype switch
        {
            PType.F16 => scalars.F16((Half)bound.FloatValue),
            PType.F32 => scalars.F32((float)bound.FloatValue),
            _ => scalars.F64(bound.FloatValue),
        };
    }

    /// <summary>An unscaled decimal of <paramref name="precision"/> digits, in the fewest bytes that hold it.</summary>
    private static ScalarValue Unscaled(ScalarStore scalars, byte precision, long value)
    {
        Span<byte> unscaled = stackalloc byte[Int256.ByteCount];
        unscaled = unscaled[..DecimalStorage.ByteWidth(DecimalStorage.ForBounds(precision, value, value))];
        DecimalStorage.WriteLittleEndian(unscaled, value);
        return scalars.Bytes(unscaled);
    }

    /// <summary>The sum of a column of <paramref name="type"/>, in the wider type the statistic has: 64 bits for an integer, ten digits more for a decimal.</summary>
    private static byte[] SumValue(ScalarStore scalars, DType type, Int128 sum) => ScalarProtobuf.SerializeValue(
        type.Kind == DTypeKind.Decimal
            ? Unscaled(scalars, (byte)Math.Min(DTypeArena.MaxDecimalPrecision, type.Precision + 10), (long)sum)
            : type.PType.IsUnsignedInteger() ? scalars.UInt64((ulong)sum) : scalars.Int64((long)sum));

    private static void CreateStrings(FlatBufferBuilder builder, IReadOnlyList<string> ids, Span<int> offsets)
    {
        for (int i = 0; i < ids.Count; i++)
        {
            offsets[i] = builder.CreateString(ids[i]);
        }
    }

    private void RequireMatchingSchema(DType batchSchema)
    {
        int fields = batchSchema.Kind == DTypeKind.Struct ? batchSchema.FieldCount : 1;
        if ((batchSchema.Kind == DTypeKind.Struct) != _isTabular || fields != _fieldCount)
        {
            throw new ArgumentException(
                $"The batch has {fields} column(s) under a {batchSchema.Kind} root; the file's " +
                $"schema has {_fieldCount} under a {_schema.Kind} one.",
                "batch");
        }
    }
}
