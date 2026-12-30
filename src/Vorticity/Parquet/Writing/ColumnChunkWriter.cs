using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Hashing;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Codecs;
using Vorticity.Compute;
using Vorticity.Parquet.Codecs;
using Vorticity.Parquet.Encodings;
using Vorticity.Parquet.Metadata;
using Vorticity.Parquet.Thrift;
using Vorticity.Types.Numerics;
using Vorticity.Writing;

namespace Vorticity.Parquet.Writing;

/// <summary>
/// One column's pages for the row group being written: rows staged in their PLAIN form as they
/// arrive, a page closed at every block of rows, and the closed pages kept until the row group is.
/// </summary>
/// <remarks>
/// <para>
/// Staging is the page's own form: the values of the rows that hold one, packed as PLAIN stores
/// them, and the validity as a bitmap. A page closes at every block of the writer's block rows
/// counted from the file's first row, the same rows in every column, which is the grid a reader of
/// this file reads a batch per page on.
/// </para>
/// <para>
/// A column of values a dictionary serves — integers of four bytes or more, floats, decimals, text
/// and binary — is probed into the core's distinct table as its rows are staged, its new values
/// appended to the dictionary in their PLAIN form as they first occur. A page is then its codes,
/// RLE_DICTIONARY, while the dictionary holds: while it stays under
/// <see cref="DictionaryPageBytes"/> and the chunk's codes and dictionary take fewer bytes than the
/// values they stand for. Once it does not, that page and the chunk's later ones are PLAIN, and the
/// dictionary page, written first in the chunk when the row group closes, holds the values coded so
/// far.
/// </para>
/// <para>
/// A page is a v2 data page: its definition levels uncompressed before its values, the values
/// compressed with the chunk's codec unless that saves less than an eighth, in which case they are
/// stored as they are and the header says so.
/// </para>
/// </remarks>
[SkipLocalsInit]
internal sealed class ColumnChunkWriter : IDisposable
{
    /// <summary>The most bytes a dictionary page may hold: past them, the chunk's later pages are PLAIN.</summary>
    internal const int DictionaryPageBytes = 1 << 20;

    private readonly WriteColumn _column;
    private readonly CompressionCodec _codec;
    private readonly int _level;
    private readonly Compressors? _compressors;
    private readonly int _blockRows;
    private readonly BlockBytes _values;
    private readonly BlockBytes _levels;
    private readonly BlockBytes _compressed;
    private readonly ChunkBytes _chunk;
    private readonly byte[] _validity;

    /// <summary>The page's validity as the words the compressing kernel takes, a block's worth.</summary>
    private readonly ulong[] _mask;

    /// <summary>A nullable boolean column's bits of the rows that hold one, packed, a block's worth; made at the first.</summary>
    private ulong[]? _packed;
    private readonly List<PageLocation> _pages = [];

    /// <summary>Whether the column's values are of a kind a dictionary serves, under the profile or the hint.</summary>
    private readonly bool _eligible;

    /// <summary>The encoding the caller pinned the column's data pages to, or <see cref="ParquetEncodingHint.Auto"/>.</summary>
    private readonly ParquetEncodingHint _hint;

    /// <summary>The dictionary's values in their PLAIN form, in code order, the null left out.</summary>
    private readonly BlockBytes _entries;

    /// <summary>
    /// The 16 bytes that open this writer's extension of a page header, the identifier the standard
    /// asks an extension to start with, then room for 63 bytes of padding, zero.
    /// </summary>
    private static readonly byte[] Extension =
    [
        0x56, 0x6F, 0x72, 0x74, 0x69, 0x63, 0x69, 0x74, 0x79, 0x2E, 0x61, 0x6C, 0x69, 0x67, 0x6E, 0x01,
        .. new byte[63],
    ];

    /// <summary>The identifier's bytes, and the field's own: its type, its long-form id and its length.</summary>
    private const int ExtensionBytes = 16 + 1 + 3 + 1;

    /// <summary>
    /// The chunk's first data page's header, written as the chunk closes, where its place in the file
    /// is known: its length then puts every aligned page of the chunk on its boundary.
    /// </summary>
    private PageHeader _first;
    private readonly BlockBytes _firstHeader;

    /// <summary>
    /// Where, counted from a 64-byte boundary, the chunk's data pages were laid out as starting: the
    /// residue the first page's header brings the chunk's place in the file to.
    /// </summary>
    private int _origin;

    /// <summary>Whether a page of the chunk stores its values as they are, aligned.</summary>
    private bool _aligned;

    /// <summary>A header measured before its extension is sized.</summary>
    private readonly BlockBytes _measured;

    /// <summary>A v1 page's levels and values, assembled to be compressed together.</summary>
    private readonly BlockBytes _page;

    /// <summary>A page's codes, RLE/bit-packed behind their width.</summary>
    private readonly BlockBytes _codes;

    /// <summary>The dictionary page, written ahead of the data pages when the chunk closes.</summary>
    private readonly BlockBytes _dictionaryPage;

    private BlockOwner? _pageCodes;
    private BlockOwner? _firstOccurrences;
    private DistinctTable? _table;

    /// <summary>Whether the chunk's pages are still dictionary-encoded.</summary>
    private bool _dictionary;

    /// <summary>Where the page's codes start in the table's, or -1 when its rows were not probed.</summary>
    private int _pageFirstCode = -1;

    /// <summary>The dictionary's entries, the null not counted.</summary>
    private int _entryCount;

    /// <summary>The entries the dictionary pages written so far reference, and their PLAIN bytes.</summary>
    private int _frozenEntries;
    private int _frozenBytes;

    /// <summary>Whether a PLAIN page may take another encoding where it pays: under Auto and Smallest.</summary>
    private readonly bool _encodings;

    /// <summary>Whether a PLAIN page takes the encoding a trial of every candidate found smallest after compression: under Smallest.</summary>
    private readonly bool _trials;

    /// <summary>Under Smallest, what the trial on the chunk's first PLAIN page chose, or null before it.</summary>
    private ParquetEncoding? _smallest;

    /// <summary>A page encoded otherwise than PLAIN, and a byte array page's values without their lengths.</summary>
    private readonly BlockBytes _encoded;
    private readonly BlockBytes _data;
    private BlockOwner? _lengths;
    private BlockOwner? _prefixes;
    private BlockOwner? _suffixes;

    /// <summary>Per encoding, the chunk's data pages that took it.</summary>
    private readonly int[] _pagesBy = new int[16];

    /// <summary>Whether the chunk's pages split their bytes into streams: decided by a trial on the first page to weigh it.</summary>
    private bool? _split;

    /// <summary>The codes the chunk's dictionary pages took, and the PLAIN bytes they stand for.</summary>
    private long _codeBytes;
    private long _plainBytes;
    private int _pageRows;
    private int _pageValues;
    private int _boolBits;
    private long _chunkRows;
    private long _chunkEntries;
    private long _chunkNulls;
    private long _chunkUncompressed;
    private readonly ChunkStatistics _statistics;

    /// <summary>The chunk's size statistics, page by page.</summary>
    private readonly SizeCollector _sizes;

    /// <summary>The CRC-32 a page's checksum is computed by, made at the first.</summary>
    private Crc32? _crc;

    /// <summary>The chunk's Bloom filter, when the column asked for one.</summary>
    private readonly BloomCollector? _bloom;

    /// <summary>Whether the staged rows carry a validity bitmap: a flat column's that may be null.</summary>
    private readonly bool _rowValidity;

    /// <summary>A nested column's shredding of its top-level field's rows into entries.</summary>
    private readonly Shredder? _shredder;

    /// <summary>A nested column's page's levels, a byte per entry.</summary>
    private readonly BlockBytes? _repetitionLevels;
    private readonly BlockBytes? _definitionLevels;

    /// <summary>A nested column's page's rows and entries; its values are what <see cref="_pageRows"/> counts.</summary>
    private int _pageNestedRows;
    private int _pageEntries;

    /// <summary>The fewest rows a page of a block cut into fractions holds: below them, a page is cut by bytes.</summary>
    internal const int MinimumPageRows = 1_024;

    /// <summary>
    /// Whether a page that fills its block is left staged for the writer to close, on its threads,
    /// beside the other columns': a writer of more than one lane.
    /// </summary>
    internal bool DefersPages { get; init; }

    /// <summary>Whether each page gets a <c>crc</c>: the CRC-32 of its bytes as stored past its header.</summary>
    internal bool WriteChecksums { get; init; }

    /// <summary>The bytes a block's staged values may reach in one page before the block is cut into fractions of itself.</summary>
    internal int PageBytes { get; init; } = 1 << 20;

    /// <summary>The form of the data pages: v2, or v1 with the levels inside the compressed bytes.</summary>
    internal DataPageVersion DataPages { get; init; } = DataPageVersion.V2;

    /// <summary>
    /// Whether a page whose values are stored as they are starts them on a 64-byte boundary of the
    /// file, behind an extension of its header that a reader skips.
    /// </summary>
    internal bool AlignUncompressedPages { get; init; } = true;

    /// <summary>What encrypts the column's modules, or null for a column written in plaintext.</summary>
    internal Encryption.ColumnEncryptor? Encryptor { get; init; }

    /// <summary>The ordinal of the row group the pages being written belong to, which their modules' AAD names.</summary>
    internal int RowGroup { get; set; }

    /// <summary>A module's plaintext, made whole before it is encrypted: a header, or a page's levels and values.</summary>
    private BlockBytes? _plain;

    /// <summary>The pool the writer's buffers are of.</summary>
    // Whom the writer's blocks are counted for: the Parquet writer this column belongs to.
    private readonly MemoryAccount _account;

    /// <summary>
    /// The encoding the caller pinned the column to, which the writer checked the column takes: a
    /// dictionary is then built whatever the profile and kept while it stays within its bound, and
    /// any other encoding builds none.
    /// </summary>
    internal ParquetEncodingHint Hint
    {
        get => _hint;
        init
        {
            _hint = value;
            if (value != ParquetEncodingHint.Auto)
            {
                _eligible = value == ParquetEncodingHint.Dictionary;
                _dictionary = _eligible;
                StageApart(value is ParquetEncodingHint.DeltaLengthByteArray or ParquetEncodingHint.DeltaByteArray);
            }
        }
    }

    /// <summary>The codec of the column's pages.</summary>
    internal CompressionCodec Codec => _codec;

    /// <summary>Whether a FLOAT or DOUBLE page may be written ALP, which joins the trial of its chunk's first page.</summary>
    internal bool AllowAlp { get; init; }

    /// <summary>What the column's ALP pages encode a vector through, made at the first.</summary>
    private Encodings.Alp.Scratch? _alp;

    /// <summary>Where the rows a value first occurs at are gathered for the dictionary, made at the first.</summary>
    private CanonicalArena? _gathered;

    /// <summary>Where a nested column's values that do not lie back to back are gathered to be staged, made at the first.</summary>
    private CanonicalArena? _laid;

    /// <summary>The pages compressing on the lanes, or compressed, in the chunk's order, not yet stored into it.</summary>
    private readonly Queue<PendingPage> _pending = new();

    /// <summary>The most bytes the pages in <see cref="_pending"/> add to the chunk.</summary>
    private long _pendingBound;

    /// <summary>
    /// Whether the codes of a page the dictionary may code stand for its values, a byte array column's: its bounds, its
    /// bytes and, where the dictionary stops, its PLAIN values are read from the dictionary's entries, and no value is
    /// copied as it is staged.
    /// </summary>
    private readonly bool _codesStand;

    /// <summary>
    /// The lengths of the staged values, an int each, when <see cref="_values"/> holds their bytes alone, back to back: a
    /// byte array column's whose pages the delta encodings take, which want them so. Null when it holds them PLAIN.
    /// </summary>
    private BlockBytes? _stagedLengths;

    /// <summary>Where the dictionary's entries start in its PLAIN bytes, an int each, and where the last ends, when the codes stand for the values.</summary>
    private readonly BlockBytes? _entryStarts;

    /// <summary>The entries a page's codes take, a byte each.</summary>
    private BlockOwner? _entriesSeen;

    internal ColumnChunkWriter(WriteColumn column, CompressionCodec codec, int level, Compressors? compressors, int blockRows, CompressionProfile profile, MemoryAccount account, double bloomRate = 0, int rowGroupRows = 0)
    {
        _rowValidity = column.Nullable && !column.Nested;
        if (column.Nested)
        {
            _shredder = new Shredder(account);
            _repetitionLevels = new BlockBytes(account);
            _definitionLevels = new BlockBytes(account);
        }

        _column = column;
        _codec = codec;
        _level = level;
        _compressors = compressors;
        _blockRows = blockRows;
        // Every buffer of the column's staging and layout is counted by the writer's account: a
        // block's values alone take its rows times their width, and a wide column's take hundreds of MB.
        _values = new BlockBytes(account);
        _levels = new BlockBytes(account);
        _compressed = new BlockBytes(account);
        _chunk = new ChunkBytes(account);
        _entries = new BlockBytes(account);
        _codes = new BlockBytes(account);
        _page = new BlockBytes(account);
        _dictionaryPage = new BlockBytes(account);
        _firstHeader = new BlockBytes(account);
        _account = account;
        _measured = new BlockBytes(account);
        _validity = new byte[(blockRows + 7) / 8 + 8];
        _mask = new ulong[(blockRows + 63) >> 6];
        _statistics = new ChunkStatistics(column);
        _sizes = new SizeCollector(column);
        if (bloomRate > 0 && column.Conversion is not (ValueConversion.Bool or ValueConversion.Null))
        {
            // A flat column's chunk holds a value a row at most, a nested one's any number.
            _bloom = new BloomCollector(column, bloomRate, column.Nested || rowGroupRows <= 0 ? long.MaxValue : rowGroupRows, account);
        }
        _eligible = profile != CompressionProfile.None && column.Conversion is not (ValueConversion.Bool or ValueConversion.Null) && !column.FixedElements;
        _encodings = profile is CompressionProfile.Auto or CompressionProfile.Smallest;
        _trials = profile == CompressionProfile.Smallest;
        _encoded = new BlockBytes(account);
        _data = new BlockBytes(account);
        _dictionary = _eligible;
        _codesStand = column.Conversion == ValueConversion.ByteArray && _statistics.BoundsByEntries;
        _entryStarts = _codesStand ? new BlockBytes(account) : null;
        StageApart(_encodings && !_trials);
    }

    /// <summary>Has a byte array column's values staged apart from their lengths when <paramref name="deltas"/> says its pages take the delta encodings, and PLAIN otherwise.</summary>
    private void StageApart(bool deltas)
    {
        _stagedLengths?.Dispose();
        _stagedLengths = deltas && _codesStand ? new BlockBytes(_account) : null;
    }

    /// <summary>The bytes the staged values take in their PLAIN form.</summary>
    private long StagedBytes => (long)_values.Length + (_stagedLengths?.Length ?? 0);

    internal WriteColumn Column => _column;

    /// <summary>
    /// The bytes of the pages closed so far, waiting for the row group to close, once those
    /// compressing ahead are stored: see <see cref="SettleAsync"/>.
    /// </summary>
    internal long BufferedBytes => _chunk.Length + StagedBytes + _entries.Length;

    /// <summary>The bytes of the pages closed so far, those compressing ahead at the most they can store.</summary>
    internal long BufferedBound => BufferedBytes + _pendingBound;

    /// <summary>
    /// The lanes the column's pages compress on, shared with the file's other columns, while it
    /// encodes the pages after them; null to compress each page as it closes.
    /// </summary>
    internal PageLanes? Lanes { get; init; }

    /// <summary>
    /// Stores every page compressing ahead into the chunk, compressing here those no lane has begun and
    /// awaiting those a lane runs.
    /// </summary>
    internal ValueTask SettleAsync() => StoreSettled(steal: true) is { } running ? SettleRunningAsync(running) : default;

    /// <summary>
    /// <see cref="SettleAsync"/> from <paramref name="running"/>, the first page a lane runs: awaited, then the pages
    /// after it stored, each awaited in turn.
    /// </summary>
    private async ValueTask SettleRunningAsync(PendingPage? running)
    {
        while (running is not null)
        {
            await Execution.HeldLane.AwaitAsync(running.JoinAsync()).ConfigureAwait(false);
            running = StoreSettled(steal: true);
        }
    }

    /// <summary>
    /// Awaits the pages a lane still compresses, stored or not: what they hold, the compressors they took, are back
    /// before the writer gives its own back.
    /// </summary>
    internal ValueTask QuiesceAsync()
    {
        foreach (PendingPage page in _pending)
        {
            if (page.Running)
            {
                return QuiesceRunningAsync();
            }
        }

        return default;
    }

    private async ValueTask QuiesceRunningAsync()
    {
        foreach (PendingPage page in _pending)
        {
            await Execution.HeldLane.AwaitAsync(page.JoinAsync()).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Lends the closed chunk's bytes to <paramref name="sink"/>, its dictionary page first, between
    /// <see cref="Close"/> and <see cref="Reset"/>: they stay as they are until the sink's next flush
    /// completes, which the caller awaits before <see cref="Reset"/>.
    /// </summary>
    internal async ValueTask LendChunkAsync(ISegmentSink sink, CancellationToken cancellationToken)
    {
        if (_dictionaryPage.Length > 0)
        {
            await sink.LendAsync(_dictionaryPage.Written, cancellationToken).ConfigureAwait(false);
        }

        await sink.LendAsync(_firstHeader.Written, cancellationToken).ConfigureAwait(false);
        await _chunk.LendToAsync(sink, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether the closed chunk has a Bloom filter for <see cref="WriteBloomAsync"/> to write.</summary>
    internal bool HasBloom => _bloom is { Closed: true };

    /// <summary>Writes the closed chunk's Bloom filter, its header then its bitset, after the row group's chunks.</summary>
    /// <returns>The bytes written.</returns>
    internal ValueTask<int> WriteBloomAsync(ISegmentSink sink, CancellationToken cancellationToken) =>
        _bloom!.WriteToAsync(sink, Encryptor, RowGroup, cancellationToken);

    /// <summary>
    /// Appends <paramref name="count"/> rows of <paramref name="node"/> from <paramref name="start"/>,
    /// closing pages as blocks fill: the column's own node, or a nested column's top-level field's.
    /// </summary>
    internal void Append(CanonicalArena arena, int node, int start, int count)
    {
        if (_shredder is not null)
        {
            AppendNested(arena, node, start, count);
            return;
        }

        while (count > 0)
        {
            int take = Math.Min(count, _blockRows - _pageRows);
            Stage(arena, node, start, take);
            start += take;
            count -= take;
            if (_pageRows == _blockRows && !DefersPages)
            {
                ClosePage();
            }
        }
    }

    /// <summary>
    /// Closes the page being staged, if it holds a row: at the end of its block, or of a row group.
    /// </summary>
    /// <remarks>
    /// A block whose staged values pass <see cref="PageBytes"/> is written as pages of power-of-two
    /// fractions of it, each range halved while it passes, down to <see cref="MinimumPageRows"/>
    /// rows, so that every page still starts on the grid; a range of those that still passes is cut
    /// by bytes, which leaves the grid for this column alone. A page the dictionary codes is written
    /// whole, its codes far smaller than its values, and so is a page of booleans, a bit a row.
    /// </remarks>
    internal void ClosePage()
    {
        bool nested = _shredder is not null;
        int rows = nested ? _pageNestedRows : _pageRows;
        if (rows == 0)
        {
            return;
        }

        // The dictionary weighs the whole page first: a page it codes is never cut.
        Coding coding = Coding.Plain;
        long staged = StagedBytes;
        if (_dictionary && _pageFirstCode >= 0)
        {
            coding = EncodeCodes(_pageRows, ref staged);
            if (coding == Coding.Fallback)
            {
                StageCodes(_pageRows);
                GiveUpDictionary();
                staged = StagedBytes;
            }
        }

        int entries = nested ? _pageEntries : rows;
        if (coding == Coding.Codes || staged <= PageBytes || _column.Conversion == ValueConversion.Bool)
        {
            WritePage(new PageRange(0, rows, 0, entries, 0, _pageValues, 0, _values.Length), coding, staged);
        }
        else
        {
            using PageCuts cuts = new(this, rows, entries);
            Split(cuts, 0, _blockRows, rows);
        }

        _pageRows = 0;
        _pageValues = 0;
        _boolBits = 0;
        _pageFirstCode = -1;
        _values.Clear();
        _stagedLengths?.Clear();
        if (nested)
        {
            _pageNestedRows = 0;
            _pageEntries = 0;
            _repetitionLevels!.Clear();
            _definitionLevels!.Clear();
        }
        else
        {
            Array.Clear(_validity);
        }
    }

    /// <summary>
    /// Writes the staged rows from <paramref name="from"/> of a range of the block of
    /// <paramref name="size"/> rows, short of <paramref name="rows"/>: as one page when its values stay
    /// within <see cref="PageBytes"/>, as its two halves while they hold <see cref="MinimumPageRows"/>,
    /// and otherwise as pages of as many rows as stay within it, one at least.
    /// </summary>
    private void Split(PageCuts cuts, int from, int size, int rows)
    {
        int to = Math.Min(from + size, rows);
        if (from >= to)
        {
            return;
        }

        if (cuts.Bytes(from, to) <= PageBytes)
        {
            WritePage(cuts.Range(from, to), Coding.Plain, cuts.Bytes(from, to));
            return;
        }

        int half = size / 2;
        if (half >= MinimumPageRows)
        {
            Split(cuts, from, half, rows);
            Split(cuts, from + half, size - half, rows);
            return;
        }

        while (from < to)
        {
            int low = from + 1;
            int high = to;
            while (low < high)
            {
                int middle = low + ((high - low + 1) / 2);
                if (cuts.Bytes(from, middle) <= PageBytes)
                {
                    low = middle;
                }
                else
                {
                    high = middle - 1;
                }
            }

            WritePage(cuts.Range(from, low), Coding.Plain, cuts.Bytes(from, low));
            from = low;
        }
    }

    /// <summary>
    /// Encodes, compresses and appends the page of the staged rows <paramref name="range"/> covers:
    /// as the dictionary's codes when <paramref name="coding"/> says the whole page took them. Its values
    /// take <paramref name="plain"/> bytes in their PLAIN form, laid out or not.
    /// </summary>
    private void WritePage(in PageRange range, Coding coding, long plain)
    {
        bool nested = _shredder is not null;
        int rows = range.To - range.From;
        int entries = range.EndEntry - range.FirstEntry;
        int values = range.EndValue - range.FirstValue;
        int nulls = entries - values;
        _levels.Clear();
        int repetitionLength = 0;
        if (nested)
        {
            // The repetition levels, then the definition levels, each at the width of its maximum.
            // A level of maximum 0 is neither staged nor written.
            if (_column.MaxRepetitionLevel > 0)
            {
                repetitionLength = Levels(_repetitionLevels!.WrittenSpan[range.FirstEntry..range.EndEntry], _column.MaxRepetitionLevel);
            }

            if (_column.MaxDefinitionLevel > 0)
            {
                Levels(_definitionLevels!.WrittenSpan[range.FirstEntry..range.EndEntry], _column.MaxDefinitionLevel);
            }
        }
        else if (_column.Nullable)
        {
            // A row's level is its validity's bit, encoded from the bitmap.
            _levels.Truncate(RleHybridEncoder.EncodeBits(_validity, range.From, rows, _levels.Reserve(RleHybridEncoder.MaxSize(rows, 1))));
        }

        ReadOnlySpan<byte> body = _column.Conversion == ValueConversion.Bool
            ? _values.WrittenSpan[..((_boolBits + 7) / 8)]
            : _values.WrittenSpan[range.FirstByte..range.EndByte];

        // A byte array page's lengths, when they lie apart from its bytes.
        ReadOnlySpan<int> lengths = _stagedLengths is { Length: > 0 } apart
            ? MemoryMarshal.Cast<byte, int>(apart.WrittenSpan)[range.FirstValue..range.EndValue]
            : default;
        if (coding == Coding.Codes && _codesStand)
        {
            // The page's distinct values bound it as its values do.
            _statistics.AddEntries(_entries.WrittenSpan, MemoryMarshal.Cast<byte, int>(_entryStarts!.WrittenSpan), EntriesSeen(), nulls);
        }
        else if (_stagedLengths is not null)
        {
            _statistics.AddPage(body, lengths, nulls);
        }
        else
        {
            _statistics.AddPage(body, values, nulls);
        }

        _sizes.AddPage(
            plain,
            values,
            nested && _column.MaxRepetitionLevel > 0 ? _repetitionLevels!.WrittenSpan[range.FirstEntry..range.EndEntry] : default,
            nested && _column.MaxDefinitionLevel > 1 ? _definitionLevels!.WrittenSpan[range.FirstEntry..range.EndEntry] : default);

        ParquetEncoding encoding = ParquetEncoding.Plain;
        if (coding == Coding.Codes)
        {
            body = _codes.WrittenSpan;
            encoding = ParquetEncoding.RleDictionary;
            _frozenEntries = _entryCount;
            _frozenBytes = _entries.Length;
        }

        // A page of codes holds the dictionary's entries, which the filter takes as the chunk closes.
        if (encoding != ParquetEncoding.RleDictionary)
        {
            if (_stagedLengths is not null)
            {
                _bloom?.AddPage(body, lengths);
            }
            else
            {
                _bloom?.AddPage(body, values);
            }
        }

        if (encoding == ParquetEncoding.Plain && values > 0)
        {
            if (_stagedLengths is not null)
            {
                encoding = EncodeText(ref body, lengths);
            }
            else if (_hint is ParquetEncodingHint.Auto)
            {
                encoding = _trials ? Smallest(ref body, values) : _encodings ? Choose(ref body, values) : encoding;
            }
            else if (_hint is not (ParquetEncodingHint.Plain or ParquetEncodingHint.Dictionary))
            {
                encoding = Pin(ref body, values);
            }
        }

        _pagesBy[(int)encoding]++;

        ReadOnlySpan<byte> levels = _levels.WrittenSpan;
        ReadOnlySpan<byte> input;
        PageHeader header;
        if (DataPages == DataPageVersion.V1)
        {
            // The levels inside the page's bytes, and the whole compressed, whatever it saves.
            input = V1(levels, repetitionLength, body);
            header = new PageHeader
            {
                Type = PageType.DataPage,
                UncompressedPageSize = input.Length,
                ValueCount = entries,
                Encoding = encoding,
                DefinitionLevelEncoding = ParquetEncoding.Rle,
                RepetitionLevelEncoding = ParquetEncoding.Rle,
            };
            levels = default;
        }
        else
        {
            input = body;
            header = new PageHeader
            {
                Type = PageType.DataPageV2,
                UncompressedPageSize = levels.Length + body.Length,
                ValueCount = entries,
                NullCount = nulls,
                RowCount = rows,
                Encoding = encoding,
                DefinitionLevelsLength = levels.Length - repetitionLength,
                RepetitionLevelsLength = repetitionLength,
            };
        }

        PageTally tally = new(rows, entries, nulls, body.Length);
        if (_codec == CompressionCodec.Uncompressed)
        {
            Store(header, levels, input, compressed: false, WriteChecksums ? Checksum(levels, input) : 0, tally);
            return;
        }

        if (Lanes is { } lanes && Encryptor is null)
        {
            // On a lane when one is free, else here, but behind the pages before it either way.
            bool queued = lanes.TryTake();
            if (queued || _pending.Count > 0)
            {
                PendingPage page = new(this, lanes, header, levels, input, tally);
                _pending.Enqueue(page);
                _pendingBound += page.Bound;
                if (queued)
                {
                    page.Queue();
                }
                else
                {
                    // Never queued, so no lane can have claimed it: compressed here.
                    page.TryComplete();
                }

                StoreSettled(steal: false);
                return;
            }
        }

        ReadOnlySpan<byte> squeezed = Compress(input);
        bool compressed = header.Type == PageType.DataPage || Pays(squeezed.Length, input.Length);
        ReadOnlySpan<byte> stored = compressed ? squeezed : input;
        Store(header, levels, stored, compressed, WriteChecksums ? Checksum(levels, stored) : 0, tally);
    }

    /// <summary>Whether a v2 page's values are stored compressed: when the codec saves an eighth of their bytes, which pays for its decode.</summary>
    private static bool Pays(int compressed, int plain) => compressed <= plain - plain / 8;

    /// <summary>A page's rows, entries, nulls, and the bytes of its values before compression.</summary>
    private readonly record struct PageTally(int Rows, int Entries, int Nulls, int Body);

    /// <summary>
    /// Appends a page to the chunk: <paramref name="header"/> given the sizes of its
    /// <paramref name="stored"/> bytes and its checksum, then its <paramref name="levels"/>, a v2
    /// page's, and those bytes, encrypted as modules of the column's key when it has one.
    /// </summary>
    private void Store(PageHeader header, ReadOnlySpan<byte> levels, ReadOnlySpan<byte> stored, bool compressed, int crc, in PageTally tally)
    {
        int rows = tally.Rows;
        int entries = tally.Entries;
        int nulls = tally.Nulls;
        header.CompressedPageSize = levels.Length + stored.Length;
        if (header.Type == PageType.DataPageV2)
        {
            header.IsCompressed = compressed || _codec == CompressionCodec.Uncompressed;
        }

        if (WriteChecksums)
        {
            header.HasCrc = true;
            header.Crc = crc;
        }

        // Values stored as they are start on a 64-byte boundary of the file, behind the header's
        // extension; what lies between the header and them is the levels, inside a v1 page's bytes.
        bool aligned = AlignUncompressedPages && Encryptor is null && !compressed && tally.Body > 0;
        int lead = levels.Length + (stored.Length - tally.Body);
        long pageStart = _chunk.Length;
        int headerLength = 0;
        if (Encryptor is { } encryptor)
        {
            // Two modules: the body, the page's levels and values, and the header, whose size of the
            // page is the body's module, length to tag. The first header waits for the close.
            header.CompressedPageSize = levels.Length + stored.Length + encryptor.Overhead(Encryption.ModuleType.DataPage);
            if (_pages.Count == 0)
            {
                _first = header;
                _origin = 0;
            }
            else
            {
                headerLength = EncryptHeader(encryptor, header, Encryption.ModuleType.DataPageHeader, _pages.Count, _chunk);
            }

            EncryptBody(encryptor, levels, stored, Encryption.ModuleType.DataPage, _pages.Count, _chunk);
        }
        else if (_pages.Count == 0)
        {
            // The chunk's first data page: its header waits for the close, and the pages count their
            // places from where its values start, a boundary when they are aligned.
            _first = header;
            _origin = aligned ? -lead & 63 : 0;
        }
        else
        {
            ThriftCompactWriter writer = new(_chunk);
            header.Write(ref writer, aligned ? Padding(header, _origin + pageStart, lead) : default);
            writer.Flush();
            headerLength = (int)(_chunk.Length - pageStart);
        }

        _aligned |= aligned;
        if (Encryptor is null)
        {
            _chunk.Write(levels);
            _chunk.Write(stored);
        }

        _pages.Add(new PageLocation(pageStart, (int)(_chunk.Length - pageStart), _chunkRows));
        _chunkUncompressed += headerLength + header.UncompressedPageSize;
        _chunkRows += rows;
        _chunkEntries += entries;
        _chunkNulls += nulls;
    }

    /// <summary>
    /// Appends <paramref name="header"/> to <paramref name="into"/> as a module of
    /// <paramref name="type"/>, of data page <paramref name="page"/> or of the dictionary's; its bytes.
    /// </summary>
    private int EncryptHeader(Encryption.ColumnEncryptor encryptor, in PageHeader header, Encryption.ModuleType type, int page, System.Buffers.IBufferWriter<byte> into)
    {
        BlockBytes plain = _plain ??= new BlockBytes(_account);
        plain.Clear();
        ThriftCompactWriter writer = new(plain);
        header.Write(ref writer, default);
        writer.Flush();
        return encryptor.Encrypt(plain.Written.Span, type, RowGroup, page, into);
    }

    /// <summary>Appends a page's <paramref name="levels"/> then <paramref name="stored"/> values to <paramref name="into"/> as one module of <paramref name="type"/>.</summary>
    private void EncryptBody(Encryption.ColumnEncryptor encryptor, ReadOnlySpan<byte> levels, ReadOnlySpan<byte> stored, Encryption.ModuleType type, int page, System.Buffers.IBufferWriter<byte> into)
    {
        if (levels.IsEmpty)
        {
            encryptor.Encrypt(stored, type, RowGroup, page, into);
            return;
        }

        BlockBytes plain = _plain ??= new BlockBytes(_account);
        plain.Clear();
        plain.Write(levels);
        plain.Write(stored);
        encryptor.Encrypt(plain.Written.Span, type, RowGroup, page, into);
    }

    /// <summary>
    /// This writer's extension of <paramref name="header"/>, its identifier then as many zeros as put
    /// the values it heads, <paramref name="lead"/> bytes past it, on a 64-byte boundary, when the
    /// header starts <paramref name="at"/> bytes past one.
    /// </summary>
    private ReadOnlySpan<byte> Padding(scoped in PageHeader header, long at, int lead)
    {
        _measured.Clear();
        ThriftCompactWriter writer = new(_measured);
        header.Write(ref writer, default);
        writer.Flush();
        int pad = (int)(-(at + _measured.Length + ExtensionBytes + lead) & 63);
        return Extension.AsSpan(0, 16 + pad);
    }

    /// <summary>
    /// A v1 page's bytes before compression: the repetition levels, then the definition levels, each
    /// kind its column has behind its length, then <paramref name="body"/>.
    /// </summary>
    private ReadOnlySpan<byte> V1(ReadOnlySpan<byte> levels, int repetitionLength, ReadOnlySpan<byte> body)
    {
        bool nested = _shredder is not null;
        _page.Clear();
        if (nested && _column.MaxRepetitionLevel > 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(_page.Reserve(sizeof(int)), repetitionLength);
            _page.Write(levels[..repetitionLength]);
        }

        if (nested ? _column.MaxDefinitionLevel > 0 : _column.Nullable)
        {
            BinaryPrimitives.WriteInt32LittleEndian(_page.Reserve(sizeof(int)), levels.Length - repetitionLength);
            _page.Write(levels[repetitionLength..]);
        }

        _page.Write(body);
        return _page.WrittenSpan;
    }

    /// <summary>A page's share of the staged rows: its rows, its entries, its values and their bytes.</summary>
    private readonly record struct PageRange(int From, int To, int FirstEntry, int EndEntry, int FirstValue, int EndValue, int FirstByte, int EndByte);

    /// <summary>
    /// Where each staged row's entries, values and bytes begin, which a block cut into pages is cut
    /// by: rows to entries by the repetition levels, entries to values by the definition levels or the
    /// validity, values to bytes by their width or their lengths. Made only for a block that is cut,
    /// over blocks of the pool.
    /// </summary>
    private sealed class PageCuts : IDisposable
    {
        /// <summary>Per row, and one past the last, its first entry.</summary>
        private readonly Block<int> _entries;

        /// <summary>Per entry, and one past the last, the values before it.</summary>
        private readonly Block<int> _values;

        /// <summary>Per value of a byte array, and one past the last, its first byte in the PLAIN form; empty for a fixed width.</summary>
        private readonly Block<int> _bytes;

        private readonly int _width;

        /// <summary>The bytes of a value's PLAIN form that are not staged beside it: its length's, when the lengths lie apart.</summary>
        private readonly int _apart;

        internal PageCuts(ColumnChunkWriter writer, int rows, int entries)
        {
            WriteColumn column = writer._column;
            bool nested = writer._shredder is not null;
            _entries = Blocks.Rent<int>(rows + 1);
            _values = Blocks.Rent<int>(entries + 1);
            if (nested && column.MaxRepetitionLevel > 0)
            {
                // A row begins at each entry of repetition level 0.
                ReadOnlySpan<byte> repetition = writer._repetitionLevels!.WrittenSpan;
                int row = 0;
                for (int entry = 0; entry < entries; entry++)
                {
                    if (repetition[entry] == 0)
                    {
                        _entries[row++] = entry;
                    }
                }
            }
            else
            {
                for (int row = 0; row < rows; row++)
                {
                    _entries[row] = row;
                }
            }

            _entries[rows] = entries;
            _values[0] = 0;
            if (nested && column.MaxDefinitionLevel > 0)
            {
                ReadOnlySpan<byte> definition = writer._definitionLevels!.WrittenSpan;
                int defined = column.MaxDefinitionLevel;
                for (int entry = 0; entry < entries; entry++)
                {
                    _values[entry + 1] = _values[entry] + (definition[entry] == defined ? 1 : 0);
                }
            }
            else if (!nested && column.Nullable)
            {
                // A word of the validity at a time, its rows' bits shifted out of a register.
                ReadOnlySpan<byte> validity = writer._validity;
                int valid = 0;
                for (int row = 0; row < rows; row += 64)
                {
                    ulong word = BitWords.Load(validity, row);
                    int end = Math.Min(64, rows - row);
                    for (int k = 0; k < end; k++)
                    {
                        valid += (int)(word & 1);
                        word >>= 1;
                        _values[row + k + 1] = valid;
                    }
                }
            }
            else
            {
                for (int entry = 1; entry <= entries; entry++)
                {
                    _values[entry] = entry;
                }
            }

            if (column.Conversion == ValueConversion.ByteArray)
            {
                int values = writer._pageValues;
                _bytes = Blocks.Rent<int>(values + 1);
                int at = 0;
                if (writer._stagedLengths is { } lengths)
                {
                    _apart = sizeof(int);
                    ReadOnlySpan<int> apart = MemoryMarshal.Cast<byte, int>(lengths.WrittenSpan);
                    for (int value = 0; value < values; value++)
                    {
                        _bytes[value] = at;
                        at = checked(at + sizeof(int) + apart[value]);
                    }
                }
                else
                {
                    ReadOnlySpan<byte> plain = writer._values.WrittenSpan;
                    for (int value = 0; value < values; value++)
                    {
                        _bytes[value] = at;
                        at += sizeof(int) + BinaryPrimitives.ReadInt32LittleEndian(plain[at..]);
                    }
                }

                _bytes[values] = at;
            }
            else
            {
                _width = column.ValueWidth;
            }
        }

        /// <summary>The bytes the values of rows <paramref name="from"/> to <paramref name="to"/> take in their PLAIN form.</summary>
        internal long Bytes(int from, int to) => (long)ByteOf(_values[_entries[to]]) - ByteOf(_values[_entries[from]]);

        /// <summary>The page of rows <paramref name="from"/> to <paramref name="to"/>, its bytes where they are staged.</summary>
        internal PageRange Range(int from, int to)
        {
            int firstEntry = _entries[from];
            int endEntry = _entries[to];
            int firstValue = _values[firstEntry];
            int endValue = _values[endEntry];
            return new PageRange(from, to, firstEntry, endEntry, firstValue, endValue, ByteOf(firstValue) - (firstValue * _apart), ByteOf(endValue) - (endValue * _apart));
        }

        public void Dispose()
        {
            Blocks.Return(_entries);
            Blocks.Return(_values);
            Blocks.Return(_bytes);
        }

        private int ByteOf(int value) => _bytes.IsEmpty ? value * _width : _bytes[value];
    }

    /// <summary>A nested page's levels of one kind, RLE at the width of their maximum, after those already in the page's; their bytes.</summary>
    private int Levels(ReadOnlySpan<byte> levels, int max)
    {
        if (max == 0)
        {
            return 0;
        }

        // Encoded once into room for the most it can take, and cut to what it took.
        int width = 32 - BitOperations.LeadingZeroCount((uint)max);
        int before = _levels.Length;
        int size = RleHybridEncoder.Encode(levels, width, _levels.Reserve(RleHybridEncoder.MaxSize(levels.Length, width)));
        _levels.Truncate(before + size);
        return size;
    }

    /// <summary>
    /// <paramref name="count"/> elements of one of the arrays a page's values are encoded through,
    /// made at its first use and grown with the pages, a nested page's holding more values than rows:
    /// a column allocates only the arrays its encodings use, a fixed-width one with no null and no
    /// dictionary none.
    /// </summary>
    private Span<T> Scratch<T>(ref BlockOwner? block, int count)
        where T : unmanaged
    {
        int held = Held<T>(block).Length;
        if (held < count)
        {
            // A block of the engine's pool, which the writer gives back as it closes: the next
            // writer's columns rent the same blocks rather than allocate their arrays again.
            int grown = Math.Max(count, Math.Max(_blockRows, held * 2));
            block?.Dispose();
            block = null;
            block = _account.Rent(checked(grown * Unsafe.SizeOf<T>()), 64);
        }

        return Held<T>(block)[..count];
    }

    /// <summary>The elements one of the scratch arrays holds; empty before its first use.</summary>
    private static Span<T> Held<T>(BlockOwner? block)
        where T : unmanaged =>
        block is null ? default : MemoryMarshal.Cast<byte, T>(block.WritableSpan);

    /// <summary>
    /// Appends a nested column's rows: each block's worth shredded into entries, whose levels the
    /// page takes and whose values it stages densely, a range of the leaf where they lie back to
    /// back and gathered where they do not.
    /// </summary>
    private void AppendNested(CanonicalArena arena, int node, int start, int count)
    {
        Shredder shredder = _shredder!;
        while (count > 0)
        {
            int take = Math.Min(count, _blockRows - _pageNestedRows);
            shredder.Shred(arena, node, start, take, _column);
            if (_column.MaxRepetitionLevel > 0)
            {
                _repetitionLevels!.Write(shredder.Repetition);
            }

            if (_column.MaxDefinitionLevel > 0)
            {
                _definitionLevels!.Write(shredder.Definition);
            }

            _pageEntries = checked(_pageEntries + shredder.Count);
            int values = shredder.Values;
            if (values > 0)
            {
                if (shredder.Contiguous)
                {
                    StageDense(arena, shredder.Leaf, shredder.ValueRows[0], values);
                }
                else
                {
                    // Gathered in an arena of the column's own, over the batch's buffers: the columns of a block stage side
                    // by side, and the batch's arena is read by all of them, written by none.
                    CanonicalArena laid = _laid ??= new CanonicalArena(4, _account);
                    try
                    {
                        StageDense(laid, CanonicalFilter.Apply(laid, laid.ReferenceFrom(arena, shredder.Leaf), shredder.ValueRows), 0, values);
                    }
                    finally
                    {
                        laid.ResetKeepingBlocks();
                    }
                }
            }

            _pageNestedRows += take;
            start += take;
            count -= take;
            if (_pageNestedRows == _blockRows && !DefersPages)
            {
                ClosePage();
            }
        }
    }

    /// <summary>Stages <paramref name="count"/> rows of <paramref name="index"/> from <paramref name="start"/>, every one a value: a nested page's.</summary>
    private void StageDense(CanonicalArena arena, int index, int start, int count)
    {
        if (_pageRows == 0)
        {
            _pageFirstCode = _dictionary ? _table?.Rows ?? 0 : -1;
        }

        if (_dictionary && _pageFirstCode >= 0)
        {
            Probe(arena, index, start, count);
        }

        if (!Coded)
        {
            StageValues(arena, arena.GetNode(index), start, count, count, _values);
        }

        _pageRows += count;
        _pageValues += count;
    }

    /// <summary>
    /// Ends the chunk's pages before <see cref="Close"/>: the page being staged closed when
    /// <paramref name="partial"/>, and every page compressing ahead stored, those a lane runs awaited.
    /// </summary>
    /// <param name="partial">
    /// Whether the page being staged closes with the chunk: at the file's end. Otherwise its rows,
    /// short of a block, wait for the next row group, which keeps every row group whole blocks.
    /// </param>
    internal ValueTask EndPagesAsync(bool partial)
    {
        if (partial)
        {
            ClosePage();
        }

        return SettleAsync();
    }

    /// <summary>
    /// The chunk's pages and what its metadata says of them, the chunk starting at
    /// <paramref name="offset"/> in the file, once <see cref="EndPagesAsync"/> has ended them; the
    /// caller writes it there with <see cref="LendChunkAsync"/> and calls <see cref="Reset"/> once the
    /// sink has flushed it.
    /// </summary>
    /// <param name="offset">Where the chunk goes in the file.</param>
    internal ChunkResult Close(long offset)
    {
        Debug.Assert(_pending.Count == 0, "The pages compressing ahead are stored before the chunk closes.");
        WriteDictionaryPage(offset);
        long dictionary = _dictionaryPage.Length;
        WriteFirstHeader(offset + dictionary);
        long first = _firstHeader.Length;
        PageLocation[] pages = new PageLocation[_pages.Count];
        for (int i = 0; i < pages.Length; i++)
        {
            PageLocation page = _pages[i];
            pages[i] = i == 0
                ? page with { Offset = offset + dictionary, Size = (int)first + page.Size }
                : page with { Offset = offset + dictionary + first + page.Offset };
        }

        uint encodings = dictionary > 0 ? 1u << (int)ParquetEncoding.Plain : 0;
        for (int encoding = 0; encoding < _pagesBy.Length; encoding++)
        {
            if (_pagesBy[encoding] > 0)
            {
                encodings |= 1u << encoding;
            }
        }

        if (_column.MaxDefinitionLevel > 0 || _column.MaxRepetitionLevel > 0)
        {
            encodings |= 1u << (int)ParquetEncoding.Rle;
        }

        // The dictionary page's entries are the values of the pages of codes.
        _bloom?.Close(_entries.WrittenSpan[.._frozenBytes], _pagesBy[(int)ParquetEncoding.RleDictionary] > 0 ? _frozenEntries : 0);
        return new ChunkResult(
            offset,
            offset + dictionary,
            dictionary > 0 ? offset : -1,
            _chunkRows,
            _chunkEntries,
            _chunkNulls,
            _chunkUncompressed,
            _chunk.Length + dictionary + first,
            encodings,
            _statistics.Close(),
            pages,
            (int[])_pagesBy.Clone(),
            _sizes.Close(),
            DataPages == DataPageVersion.V1 ? PageType.DataPage : PageType.DataPageV2);
    }

    /// <summary>Forgets the closed chunk, keeping the buffers for the next row group's.</summary>
    internal void Reset()
    {
        _chunk.Clear();
        _firstHeader.Clear();
        _first = default;
        _origin = 0;
        _aligned = false;
        _pages.Clear();
        _chunkRows = 0;
        _chunkEntries = 0;
        _chunkNulls = 0;
        _chunkUncompressed = 0;
        if (Coded && _pageRows > 0)
        {
            // The page carried into the next row group: its values, before the dictionary that holds them goes.
            StageCodes(_pageRows);
        }

        _table?.Reset();
        _entries.Clear();
        _entryStarts?.Clear();
        _dictionaryPage.Clear();
        _entryCount = 0;
        _frozenEntries = 0;
        _frozenBytes = 0;
        Array.Clear(_pagesBy);
        _split = null;
        _smallest = null;
        _codeBytes = 0;
        _plainBytes = 0;
        _dictionary = _eligible;

        // A page carried into the next row group was probed into the table just reset: it is PLAIN.
        _pageFirstCode = -1;
    }

    public void Dispose()
    {
        // A page a lane still compresses is let go: the lane gives its blocks back as it finishes, and the file awaited it
        // before giving back the compressors it took (QuiesceAsync).
        while (_pending.Count > 0)
        {
            _pending.Dequeue().Dispose();
        }

        _pendingBound = 0;
        _values.Dispose();
        _levels.Dispose();
        _compressed.Dispose();
        _chunk.Dispose();
        _entries.Dispose();
        _codes.Dispose();
        _page.Dispose();
        _dictionaryPage.Dispose();
        _firstHeader.Dispose();
        _plain?.Dispose();
        _stagedLengths?.Dispose();
        _entryStarts?.Dispose();
        _entriesSeen?.Dispose();
        _measured.Dispose();
        _encoded.Dispose();
        _data.Dispose();
        _repetitionLevels?.Dispose();
        _bloom?.Dispose();
        _shredder?.Dispose();
        _definitionLevels?.Dispose();
        _table?.Reset();
        _pageCodes?.Dispose();
        _firstOccurrences?.Dispose();
        _lengths?.Dispose();
        _prefixes?.Dispose();
        _suffixes?.Dispose();
        _gathered?.Reset();
        _laid?.Reset();
    }

    private void Stage(CanonicalArena arena, int index, int start, int count)
    {
        if (_pageRows == 0)
        {
            _pageFirstCode = _dictionary ? _table?.Rows ?? 0 : -1;
        }

        CanonicalNode node = arena.GetNode(index);
        ValidityMask mask = ValidityMask.From(arena, node.Validity);
        int values;
        if (_column.Nullable)
        {
            if (mask.AllValid)
            {
                BitmapKernels.SetRange(_validity, _pageRows, count);
            }
            else if (!mask.AllInvalid)
            {
                BitmapKernels.CopyRange(mask.Bits, mask.BitOffset + start, _validity, _pageRows, count);
            }

            values = BitmapKernels.CountSet(_validity, _pageRows, count);
        }
        else
        {
            if (!mask.AllValid && BitmapKernels.CountSet(mask.Bits, mask.BitOffset + start, count) != count)
            {
                throw new VortexSchemaException($"The column '{_column.Name}' is not nullable and is given a null.");
            }

            values = count;
        }

        if (_dictionary && _pageFirstCode >= 0)
        {
            Probe(arena, index, start, count);
        }

        if (values > 0 && !Coded)
        {
            StageValues(arena, node, start, count, values, _values);
        }

        _pageRows += count;
        _pageValues += values;
    }

    /// <summary>
    /// Gives the dictionary up for the rest of the chunk, and the distinct table's buffers back to
    /// the pool at once rather than at the chunk's close: the columns of a wide schema whose values
    /// are all distinct then pass the same few buffers on, where each would hold its own.
    /// </summary>
    private void GiveUpDictionary()
    {
        _dictionary = false;
        _table?.Reset();
    }

    /// <summary>
    /// Probes the rows into the chunk's distinct table and appends the values that first occur
    /// among them to the dictionary, in code order, the null left out.
    /// </summary>
    private void Probe(CanonicalArena arena, int index, int start, int count)
    {
        CanonicalNode node = arena.GetNode(index);
        DistinctTable? table = _table ??= DistinctTable.For(node);
        if (table is null)
        {
            _dictionary = false;
            _pageFirstCode = -1;
            return;
        }

        int rowsBefore = table.Rows;
        int distinctBefore = table.Distinct;
        table.Probe(arena, node, start, count);
        if (table.Abandoned)
        {
            // The rows probed before these take their values from the dictionary while it is there; these take their own.
            StageCodes(rowsBefore - _pageFirstCode);
            GiveUpDictionary();
            _pageFirstCode = -1;
            return;
        }

        int distinct = table.Distinct;
        if (distinct == distinctBefore)
        {
            return;
        }

        int nullCode = table.NullCode;
        ReadOnlySpan<int> first = table.FirstRows;
        Span<int> firsts = Scratch<int>(ref _firstOccurrences, distinct - distinctBefore);
        int found = 0;
        for (int code = distinctBefore; code < distinct; code++)
        {
            if (code != nullCode)
            {
                firsts[found++] = start + (first[code] - rowsBefore);
            }
        }

        if (found > 0)
        {
            // Gathered in the column's own arena, over the batch's buffers: the columns of a block
            // stage side by side, and the batch's arena is read by all of them, written by none.
            CanonicalArena gathered = _gathered ??= new CanonicalArena(4, _account);
            try
            {
                int entries = CanonicalFilter.Apply(gathered, gathered.ReferenceFrom(arena, index), firsts[..found]);
                int at = _entries.Length;
                StageValues(gathered, gathered.GetNode(entries), 0, found, found, _entries);
                NoteEntries(at, found);
            }
            finally
            {
                gathered.ResetKeepingBlocks();
            }

            _entryCount += found;
        }
    }

    /// <summary>
    /// The page as codes into the dictionary, when the dictionary stays under its bound and the
    /// chunk's codes and dictionary take fewer bytes than the PLAIN values of its pages so far, this
    /// page's <paramref name="plain"/> among them: those staged, or those its codes stand for.
    /// </summary>
    private Coding EncodeCodes(int rows, ref long plain)
    {
        DistinctTable table = _table!;
        ReadOnlySpan<int> codes = table.Codes.Slice(_pageFirstCode, rows);
        int nullCode = table.NullCode;
        int count = 0;
        ReadOnlySpan<uint> pageCodes;
        if (nullCode < 0)
        {
            // No row of the chunk so far is null, this page's neither: its codes are the entries'
            // indices as they are.
            pageCodes = MemoryMarshal.Cast<int, uint>(codes);
            count = rows;
        }
        else
        {
            // The null rows hold no index, and the null's code holds no entry: the valid rows' codes packed by the
            // compressing kernel, a validity word at a time, then each past the null's taken down by one.
            Span<uint> kept = Scratch<uint>(ref _pageCodes, rows);
            ReadOnlySpan<uint> all = MemoryMarshal.Cast<int, uint>(codes);
            if (_rowValidity)
            {
                Span<ulong> mask = ValidWords(0, rows);
                foreach (ulong word in mask)
                {
                    count += BitOperations.PopCount(word);
                }

                MaskFilter.Compress(all, mask, kept[..count]);
            }
            else
            {
                all.CopyTo(kept);
                count = rows;
            }

            pageCodes = kept[..count];
            PastTheNull(kept[..count], (uint)nullCode);
        }

        if (count == 0)
        {
            // A page of nulls has no value for either encoding to weigh.
            return Coding.Plain;
        }

        if (_entries.Length > DictionaryPageBytes)
        {
            return Coding.Fallback;
        }

        if (_codesStand)
        {
            plain = PlainOf(pageCodes);
        }

        int width = Math.Max(1, 32 - BitOperations.LeadingZeroCount((uint)(_entryCount - 1)));
        // Priced by writing them, and dropped when the dictionary stops here.
        _codes.Clear();
        Span<byte> into = _codes.Reserve(1 + RleHybridEncoder.MaxSize(count, width));
        into[0] = (byte)width;
        int size = 1 + RleHybridEncoder.Encode(pageCodes, width, into[1..]);
        _codes.Truncate(size);

        // The dictionary pays while the chunk's codes and the dictionary page together take fewer
        // bytes than the values they stand for: a column of values that seldom repeat stops here,
        // its dictionary as large as its values. A column pinned to it keeps it within its bound.
        if (_hint != ParquetEncodingHint.Dictionary && _entries.Length + _codeBytes + size >= _plainBytes + plain)
        {
            return Coding.Fallback;
        }

        if (_codesStand)
        {
            See(pageCodes);
        }

        _codeBytes += size;
        _plainBytes += plain;
        return Coding.Codes;
    }

    /// <summary>Each code past <paramref name="nullCode"/> taken down by one, a vector at a time: the entries' indices, the null's code holding none.</summary>
    private static void PastTheNull(Span<uint> codes, uint nullCode)
    {
        int i = 0;
        ref uint code = ref MemoryMarshal.GetReference(codes);
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<uint> bound = Vector256.Create(nullCode);
            for (; i <= codes.Length - Vector256<uint>.Count; i += Vector256<uint>.Count)
            {
                Vector256<uint> lanes = Vector256.LoadUnsafe(ref code, (nuint)i);
                (lanes + Vector256.GreaterThan(lanes, bound)).StoreUnsafe(ref code, (nuint)i);
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            Vector128<uint> bound = Vector128.Create(nullCode);
            for (; i <= codes.Length - Vector128<uint>.Count; i += Vector128<uint>.Count)
            {
                Vector128<uint> lanes = Vector128.LoadUnsafe(ref code, (nuint)i);
                (lanes + Vector128.GreaterThan(lanes, bound)).StoreUnsafe(ref code, (nuint)i);
            }
        }

        for (; i < codes.Length; i++)
        {
            uint value = Unsafe.Add(ref code, i);
            Unsafe.Add(ref code, i) = value > nullCode ? value - 1 : value;
        }
    }

    /// <summary>Whether the page being staged holds its values as codes alone.</summary>
    private bool Coded => _codesStand && _dictionary && _pageFirstCode >= 0;

    /// <summary>The bytes the values <paramref name="codes"/> stand for take in their PLAIN form.</summary>
    private long PlainOf(ReadOnlySpan<uint> codes)
    {
        ReadOnlySpan<int> starts = MemoryMarshal.Cast<byte, int>(_entryStarts!.WrittenSpan);
        long bytes = 0;
        foreach (uint code in codes)
        {
            bytes += starts[(int)code + 1] - starts[(int)code];
        }

        return bytes;
    }

    /// <summary>Notes the entries <paramref name="codes"/> take, for <see cref="EntriesSeen"/>.</summary>
    private void See(ReadOnlySpan<uint> codes)
    {
        // A byte an entry: a store that waits on none before it, where a bit would wait on its word's last.
        Span<byte> seen = Scratch<byte>(ref _entriesSeen, SeenBytes);
        seen.Clear();
        foreach (uint code in codes)
        {
            seen[(int)code] = 1;
        }
    }

    /// <summary>A byte an entry of the dictionary, to a multiple of eight.</summary>
    private int SeenBytes => (_entryCount + 7) & ~7;

    /// <summary>Per entry of the dictionary, 1 when the page last coded takes it, then zeros to a multiple of eight.</summary>
    private ReadOnlySpan<byte> EntriesSeen() => Held<byte>(_entriesSeen)[..SeenBytes];

    /// <summary>
    /// Stages the PLAIN values of the page's first <paramref name="rows"/> rows from the dictionary's entries their codes
    /// name, when the codes stood for them until now: the dictionary stops here, or the row group it is of ends.
    /// </summary>
    private void StageCodes(int rows)
    {
        if (!_codesStand || rows == 0)
        {
            return;
        }

        DistinctTable table = _table!;
        ReadOnlySpan<int> codes = table.Codes.Slice(_pageFirstCode, rows);
        ReadOnlySpan<int> starts = MemoryMarshal.Cast<byte, int>(_entryStarts!.WrittenSpan);
        ReadOnlySpan<byte> entries = _entries.WrittenSpan;

        // The null's code holds no entry, and those after it stand one past theirs.
        int nullCode = table.NullCode < 0 ? int.MaxValue : table.NullCode;
        long bytes = 0;
        foreach (int code in codes)
        {
            if (code != nullCode)
            {
                int entry = code - (code > nullCode ? 1 : 0);
                bytes += starts[entry + 1] - starts[entry];
            }
        }

        RequirePageRoom(bytes);
        Span<byte> into = _values.GetSpan((int)bytes + Vector128<byte>.Count);
        int at = 0;
        foreach (int code in codes)
        {
            if (code == nullCode)
            {
                continue;
            }

            int entry = code - (code > nullCode ? 1 : 0);
            int start = starts[entry];
            int length = starts[entry + 1] - start;
            if (_stagedLengths is { } lengths)
            {
                start += sizeof(int);
                length -= sizeof(int);
                BinaryPrimitives.WriteInt32LittleEndian(lengths.Reserve(sizeof(int)), length);
            }

            if (length <= Vector128<byte>.Count && start + Vector128<byte>.Count <= entries.Length)
            {
                // The vector's bytes past the value fall where the next goes, or in the slack.
                Vector128.Create(entries.Slice(start, Vector128<byte>.Count)).CopyTo(into[at..]);
            }
            else
            {
                entries.Slice(start, length).CopyTo(into[at..]);
            }

            at += length;
        }

        _values.Advance(at);
    }

    /// <summary>Throws when a page's values take more than one buffer holds.</summary>
    private static void RequirePageRoom(long bytes)
    {
        if (bytes > Array.MaxLength - ShortText)
        {
            throw new InvalidOperationException($"The page's values take {bytes} bytes, past what one buffer can hold.");
        }
    }

    /// <summary>Notes where the dictionary's <paramref name="count"/> newest entries end in its PLAIN bytes, the first starting at <paramref name="at"/>.</summary>
    private void NoteEntries(int at, int count)
    {
        if (_entryStarts is not { } starts)
        {
            return;
        }

        if (at == 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(starts.Reserve(sizeof(int)), 0);
        }

        ReadOnlySpan<byte> entries = _entries.WrittenSpan;
        Span<int> ends = MemoryMarshal.Cast<byte, int>(starts.Reserve(count * sizeof(int)));
        for (int i = 0; i < ends.Length; i++)
        {
            at += sizeof(int) + BinaryPrimitives.ReadInt32LittleEndian(entries[at..]);
            ends[i] = at;
        }
    }

    /// <summary>
    /// The encoding a PLAIN page takes where another pays, <paramref name="body"/> then its bytes:
    /// DELTA_BINARY_PACKED for integers and DELTA_BYTE_ARRAY for fixed-length byte arrays, priced
    /// exactly, and where neither pays BYTE_STREAM_SPLIT under a codec, by a trial, as for floats; the
    /// delta encodings of byte arrays, priced exactly; RLE for booleans. An encoding is taken when it
    /// saves an eighth of the bytes, which pays for its slower decode, but for a byte array's lengths,
    /// which always do.
    /// </summary>
    private ParquetEncoding Choose(ref ReadOnlySpan<byte> body, int count)
    {
        switch (_column.Physical)
        {
            // Under a codec, an integer's encodings are priced by what the codec makes of them, on the
            // chunk's first PLAIN page: deltas a codec cannot compress further can store more than
            // the plain values or their split bytes it does, timestamps a few seconds apart among them.
            case PhysicalType.Int32 or PhysicalType.Int64 when _codec != CompressionCodec.Uncompressed:
                return Smallest(ref body, count, eighth: true);

            case PhysicalType.Int32:
            {
                // Priced by writing it, and dropped when it does not pay.
                ReadOnlySpan<int> values = MemoryMarshal.Cast<byte, int>(body);
                _encoded.Clear();
                int size = DeltaBinaryPacked.Encode32(values, _encoded.Reserve(DeltaBinaryPacked.MaxSize32(values.Length)));
                if (size > body.Length - (body.Length / 8))
                {
                    return Split(ref body, sizeof(int));
                }

                _encoded.Truncate(size);
                body = _encoded.WrittenSpan;
                return ParquetEncoding.DeltaBinaryPacked;
            }

            case PhysicalType.Int64:
            {
                ReadOnlySpan<long> values = MemoryMarshal.Cast<byte, long>(body);
                _encoded.Clear();
                int size = DeltaBinaryPacked.Encode64(values, _encoded.Reserve(DeltaBinaryPacked.MaxSize64(values.Length)));
                if (size > body.Length - (body.Length / 8))
                {
                    return Split(ref body, sizeof(long));
                }

                _encoded.Truncate(size);
                body = _encoded.WrittenSpan;
                return ParquetEncoding.DeltaBinaryPacked;
            }

            case PhysicalType.Float:
                return AllowAlp ? Smallest(ref body, count, eighth: true) : Split(ref body, sizeof(float));

            case PhysicalType.Double:
                return AllowAlp ? Smallest(ref body, count, eighth: true) : Split(ref body, sizeof(double));

            case PhysicalType.FixedLenByteArray:
                return ChooseFixed(ref body, count);

            case PhysicalType.ByteArray when _column.Conversion == ValueConversion.ByteArray:
                return ChooseBytes(ref body, count);

            case PhysicalType.Boolean:
            {
                int size = RunsSize(body, count);
                if (size >= body.Length)
                {
                    return ParquetEncoding.Plain;
                }

                body = Runs(body, count, size);
                return ParquetEncoding.Rle;
            }

            default:
                return ParquetEncoding.Plain;
        }
    }

    /// <summary>
    /// The page in the encoding the caller pinned its column to, <paramref name="body"/> then its
    /// bytes, unpriced: the writer checked the column's type takes it.
    /// </summary>
    private ParquetEncoding Pin(ref ReadOnlySpan<byte> body, int count)
    {
        ParquetEncoding encoding = EncodingOf(_hint);
        body = Encode(encoding, body, count);
        return encoding;
    }

    /// <summary>
    /// Under <see cref="CompressionProfile.Smallest"/>: the encoding that stores the chunk's first
    /// PLAIN page in the fewest bytes, each candidate encoded and compressed by the chunk's codec at
    /// its level, PLAIN among them; every later PLAIN page of the chunk then takes it.
    /// </summary>
    private ParquetEncoding Smallest(ref ReadOnlySpan<byte> body, int count, bool eighth = false)
    {
        if (_smallest is null)
        {
            // Under Auto, a candidate is taken when it saves an eighth of what PLAIN stores, which
            // pays for its slower decode; under Smallest, when it saves a byte.
            ParquetEncoding best = ParquetEncoding.Plain;
            long plain = Stored(body);
            long least = eighth ? plain - (plain / 8) + 1 : plain;
            foreach (ParquetEncoding candidate in Candidates())
            {
                long stored = Stored(Encode(candidate, body, count));
                if (stored < least)
                {
                    least = stored;
                    best = candidate;
                }
            }

            _smallest = best;
        }

        if (_smallest is ParquetEncoding.Plain)
        {
            return ParquetEncoding.Plain;
        }

        body = Encode(_smallest.Value, body, count);
        return _smallest.Value;
    }

    /// <summary>The encodings other than PLAIN the standard gives the column's physical type, as a dictionary's fallback.</summary>
    private ReadOnlySpan<ParquetEncoding> Candidates() => _column.Physical switch
    {
        PhysicalType.Int32 or PhysicalType.Int64 => [ParquetEncoding.DeltaBinaryPacked, ParquetEncoding.ByteStreamSplit],
        PhysicalType.Float or PhysicalType.Double when AllowAlp => [ParquetEncoding.ByteStreamSplit, ParquetEncoding.Alp],
        PhysicalType.Float or PhysicalType.Double => [ParquetEncoding.ByteStreamSplit],
        PhysicalType.ByteArray => [ParquetEncoding.DeltaLengthByteArray, ParquetEncoding.DeltaByteArray],
        PhysicalType.FixedLenByteArray => [ParquetEncoding.DeltaByteArray, ParquetEncoding.ByteStreamSplit],
        PhysicalType.Boolean => [ParquetEncoding.Rle],
        _ => [],
    };

    /// <summary>The bytes a page of <paramref name="bytes"/> takes in the file: compressed when that saves an eighth, as is.</summary>
    private long Stored(ReadOnlySpan<byte> bytes)
    {
        if (_codec == CompressionCodec.Uncompressed)
        {
            return bytes.Length;
        }

        int compressed = Compress(bytes).Length;
        return compressed <= bytes.Length - (bytes.Length / 8) ? compressed : bytes.Length;
    }

    /// <summary>
    /// The PLAIN page <paramref name="body"/> of <paramref name="count"/> values in
    /// <paramref name="encoding"/>, one the standard gives the column's physical type; its bytes.
    /// </summary>
    private ReadOnlySpan<byte> Encode(ParquetEncoding encoding, ReadOnlySpan<byte> body, int count)
    {
        _encoded.Clear();
        switch (encoding)
        {
            case ParquetEncoding.DeltaBinaryPacked when _column.Physical == PhysicalType.Int32:
            {
                ReadOnlySpan<int> values = MemoryMarshal.Cast<byte, int>(body);
                _encoded.Truncate(DeltaBinaryPacked.Encode32(values, _encoded.Reserve(DeltaBinaryPacked.MaxSize32(values.Length))));
                break;
            }

            case ParquetEncoding.DeltaBinaryPacked:
            {
                ReadOnlySpan<long> values = MemoryMarshal.Cast<byte, long>(body);
                _encoded.Truncate(DeltaBinaryPacked.Encode64(values, _encoded.Reserve(DeltaBinaryPacked.MaxSize64(values.Length))));
                break;
            }

            case ParquetEncoding.ByteStreamSplit:
                ByteStreamSplit.Encode(body, _column.ValueWidth, _encoded.Reserve(body.Length));
                break;

            case ParquetEncoding.DeltaLengthByteArray:
            {
                ReadOnlySpan<byte> data = Unprefix(body, count);
                ReadOnlySpan<int> lengths = Held<int>(_lengths)[..count];
                EncodeLengths(data, lengths);
                break;
            }

            case ParquetEncoding.DeltaByteArray:
            {
                // A fixed-length array's values lie back to back, each the type's length.
                ReadOnlySpan<byte> data = body;
                if (_column.Physical == PhysicalType.ByteArray)
                {
                    data = Unprefix(body, count);
                }
                else
                {
                    Scratch<int>(ref _lengths, count).Fill(_column.ValueWidth);
                }

                ReadOnlySpan<int> lengths = Held<int>(_lengths)[..count];
                Span<int> prefixes = Scratch<int>(ref _prefixes, count);
                Span<int> suffixes = Scratch<int>(ref _suffixes, count);
                int rest = DeltaByteArrays.Prefixes(data, lengths, prefixes, suffixes);
                DeltaByteArrays.EncodePrefixes(data, lengths, prefixes, suffixes, _encoded.Reserve(DeltaByteArrays.SizePrefixes(prefixes, suffixes, rest)));
                break;
            }

            case ParquetEncoding.Alp when _column.Physical == PhysicalType.Float:
            {
                ReadOnlySpan<float> values = MemoryMarshal.Cast<byte, float>(body)[..count];
                _encoded.Truncate(Encodings.Alp.Encode(values, _encoded.Reserve(Encodings.Alp.MaxSize(count, sizeof(float))), _alp ??= new()));
                break;
            }

            case ParquetEncoding.Alp:
            {
                ReadOnlySpan<double> values = MemoryMarshal.Cast<byte, double>(body)[..count];
                _encoded.Truncate(Encodings.Alp.Encode(values, _encoded.Reserve(Encodings.Alp.MaxSize(count, sizeof(double))), _alp ??= new()));
                break;
            }

            case ParquetEncoding.Rle:
                return Runs(body, count, RunsSize(body, count));

            default:
                return body;
        }

        return _encoded.WrittenSpan;
    }

    /// <summary>The encoding a hint names.</summary>
    internal static ParquetEncoding EncodingOf(ParquetEncodingHint hint) => hint switch
    {
        ParquetEncodingHint.Dictionary => ParquetEncoding.RleDictionary,
        ParquetEncodingHint.DeltaBinaryPacked => ParquetEncoding.DeltaBinaryPacked,
        ParquetEncodingHint.DeltaLengthByteArray => ParquetEncoding.DeltaLengthByteArray,
        ParquetEncodingHint.DeltaByteArray => ParquetEncoding.DeltaByteArray,
        ParquetEncodingHint.ByteStreamSplit => ParquetEncoding.ByteStreamSplit,
        ParquetEncodingHint.Rle => ParquetEncoding.Rle,
        ParquetEncodingHint.Alp => ParquetEncoding.Alp,
        _ => ParquetEncoding.Plain,
    };

    /// <summary>The bytes of a boolean page as RLE, behind its four-byte length: its PLAIN bitmap planned as it lies.</summary>
    private static int RunsSize(ReadOnlySpan<byte> body, int count) => sizeof(int) + RleHybridEncoder.SizeBits(body, 0, count);

    /// <summary>The booleans of <paramref name="body"/>, a bitmap, as RLE behind their length in <paramref name="size"/> bytes.</summary>
    private ReadOnlySpan<byte> Runs(ReadOnlySpan<byte> body, int count, int size)
    {
        _encoded.Clear();
        Span<byte> into = _encoded.Reserve(size);
        BinaryPrimitives.WriteInt32LittleEndian(into, size - sizeof(int));
        RleHybridEncoder.EncodeBits(body, 0, count, into[sizeof(int)..]);
        return _encoded.WrittenSpan;
    }

    /// <summary>
    /// A PLAIN byte array page's values without their lengths, which go to <see cref="_lengths"/>: into one reservation
    /// of their whole size, a value of up to sixteen bytes copied as one vector whose bytes past it fall where the next
    /// goes, or in the reservation's slack; a value the page's bytes do not hold a vector of past its start copied as it is.
    /// </summary>
    private ReadOnlySpan<byte> Unprefix(ReadOnlySpan<byte> body, int count)
    {
        Span<int> lengths = Scratch<int>(ref _lengths, count);
        _data.Clear();
        int total = body.Length - (count * sizeof(int));
        Span<byte> into = _data.GetSpan(total + Vector128<byte>.Count);
        ref byte from = ref MemoryMarshal.GetReference(body);
        ref byte to = ref MemoryMarshal.GetReference(into);
        int at = 0;
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(body[at..]);
            lengths[i] = length;
            at += sizeof(int);
            if ((uint)length > (uint)(body.Length - at))
            {
                // Held to the page's bytes, a value's length holds the vector copies below to the reservation.
                throw new InvalidOperationException($"A PLAIN page's value {i} of {length} bytes runs past the page's {body.Length}.");
            }

            if (length <= Vector128<byte>.Count && at + Vector128<byte>.Count <= body.Length)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref to, written), Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref from, at)));
            }
            else
            {
                body.Slice(at, length).CopyTo(into[written..]);
            }

            at += length;
            written += length;
        }

        _data.Advance(written);
        return _data.WrittenSpan;
    }

    /// <summary>
    /// BYTE_STREAM_SPLIT for values of <paramref name="width"/> bytes under a codec, when the trial on
    /// the chunk's first page to get here found the codec makes the split values an eighth smaller
    /// than the PLAIN ones; PLAIN otherwise.
    /// </summary>
    private ParquetEncoding Split(ref ReadOnlySpan<byte> body, int width)
    {
        if (_codec == CompressionCodec.Uncompressed || _split == false)
        {
            return ParquetEncoding.Plain;
        }

        _encoded.Clear();
        ByteStreamSplit.Encode(body, width, _encoded.Reserve(body.Length));
        if (_split is null)
        {
            // The trial: what the codec makes of either form of the page.
            int plain = Compress(body).Length;
            int split = Compress(_encoded.WrittenSpan).Length;
            _split = split <= plain - (plain / 8);
            if (_split == false)
            {
                return ParquetEncoding.Plain;
            }
        }

        body = _encoded.WrittenSpan;
        return ParquetEncoding.ByteStreamSplit;
    }

    /// <summary>
    /// A fixed-length byte array page's encoding: DELTA_BYTE_ARRAY when the prefixes neighbours share
    /// save an eighth, as the sign bytes of a wide decimal's small values do, priced exactly; else
    /// BYTE_STREAM_SPLIT by trial.
    /// </summary>
    private ParquetEncoding ChooseFixed(ref ReadOnlySpan<byte> body, int count)
    {
        int width = _column.ValueWidth;
        Span<int> lengths = Scratch<int>(ref _lengths, count);
        lengths.Fill(width);
        Span<int> prefixes = Scratch<int>(ref _prefixes, count);
        Span<int> suffixes = Scratch<int>(ref _suffixes, count);
        int rest = DeltaByteArrays.Prefixes(body, lengths, prefixes, suffixes);
        int size = DeltaByteArrays.SizePrefixes(prefixes, suffixes, rest);
        if (size > body.Length - (body.Length / 8))
        {
            return Split(ref body, width);
        }

        _encoded.Clear();
        DeltaByteArrays.EncodePrefixes(body, lengths, prefixes, suffixes, _encoded.Reserve(size));
        body = _encoded.WrittenSpan;
        return ParquetEncoding.DeltaByteArray;
    }

    /// <summary>The encoding of a PLAIN byte array page, as <see cref="ChooseText"/> chooses it.</summary>
    private ParquetEncoding ChooseBytes(ref ReadOnlySpan<byte> body, int count)
    {
        ReadOnlySpan<byte> data = Unprefix(body, count);
        ParquetEncoding encoding = ChooseText(data, Held<int>(_lengths)[..count]);
        if (encoding != ParquetEncoding.Plain)
        {
            body = _encoded.WrittenSpan;
        }

        return encoding;
    }

    /// <summary>
    /// The page of byte arrays of <paramref name="lengths"/> that lie back to back in <paramref name="body"/>, in the
    /// encoding its column is pinned to or the one that pays, <paramref name="body"/> then its bytes.
    /// </summary>
    private ParquetEncoding EncodeText(ref ReadOnlySpan<byte> body, ReadOnlySpan<int> lengths)
    {
        ParquetEncoding encoding = _hint switch
        {
            ParquetEncodingHint.DeltaLengthByteArray => EncodeLengths(body, lengths),
            ParquetEncodingHint.DeltaByteArray => EncodePrefixes(body, lengths, long.MaxValue),
            _ => ChooseText(body, lengths),
        };
        if (encoding == ParquetEncoding.Plain)
        {
            // Values too few for their lengths to shrink: each behind its length.
            _encoded.Clear();
            Span<byte> plain = _encoded.Reserve(checked(body.Length + (lengths.Length * sizeof(int))));
            foreach (int length in lengths)
            {
                BinaryPrimitives.WriteInt32LittleEndian(plain, length);
                body[..length].CopyTo(plain[sizeof(int)..]);
                body = body[length..];
                plain = plain[(sizeof(int) + length)..];
            }
        }

        body = _encoded.WrittenSpan;
        return encoding;
    }

    /// <summary>
    /// The encoding of byte arrays of <paramref name="lengths"/> that lie back to back in <paramref name="data"/>, laid out in
    /// <see cref="_encoded"/>: DELTA_LENGTH_BYTE_ARRAY, its lengths delta-encoded ahead of its bytes, which the standard
    /// prefers to PLAIN, or DELTA_BYTE_ARRAY when the prefixes values share save an eighth more, its rebuild costing a copy per
    /// value on read. PLAIN, nothing laid out, when the encoded lengths are no shorter than they were.
    /// </summary>
    private ParquetEncoding ChooseText(ReadOnlySpan<byte> data, ReadOnlySpan<int> lengths)
    {
        // Priced by writing the lengths, which most pages keep, with room for the values behind them.
        _encoded.Clear();
        long room = Math.Min(Array.MaxLength, (long)DeltaBinaryPacked.MaxSize32(lengths.Length) + data.Length);
        _encoded.Advance(DeltaBinaryPacked.Encode32(lengths, _encoded.GetSpan((int)room)));
        int byLength = checked(_encoded.Length + data.Length);
        if (EncodePrefixes(data, lengths, byLength - (byLength / 8)) == ParquetEncoding.DeltaByteArray)
        {
            return ParquetEncoding.DeltaByteArray;
        }

        if (byLength >= data.Length + ((long)lengths.Length * sizeof(int)))
        {
            return ParquetEncoding.Plain;
        }

        _encoded.Write(data);
        return ParquetEncoding.DeltaLengthByteArray;
    }

    /// <summary>The byte arrays of <paramref name="lengths"/> in <paramref name="data"/> as DELTA_LENGTH_BYTE_ARRAY, in <see cref="_encoded"/>.</summary>
    private ParquetEncoding EncodeLengths(ReadOnlySpan<byte> data, ReadOnlySpan<int> lengths)
    {
        _encoded.Clear();
        DeltaByteArrays.EncodeLengths(lengths, data, _encoded.Reserve(DeltaByteArrays.SizeLengths(lengths, data.Length)));
        return ParquetEncoding.DeltaLengthByteArray;
    }

    /// <summary>
    /// The byte arrays of <paramref name="lengths"/> in <paramref name="data"/> as DELTA_BYTE_ARRAY, in <see cref="_encoded"/>, when
    /// that takes <paramref name="most"/> bytes at most; PLAIN, nothing changed, when it takes more.
    /// </summary>
    private ParquetEncoding EncodePrefixes(ReadOnlySpan<byte> data, ReadOnlySpan<int> lengths, long most)
    {
        Span<int> prefixes = Scratch<int>(ref _prefixes, lengths.Length);
        Span<int> suffixes = Scratch<int>(ref _suffixes, lengths.Length);
        int rest = DeltaByteArrays.Prefixes(data, lengths, prefixes, suffixes);
        if (rest > most)
        {
            // The values' rests alone pass it: their lengths need no pricing.
            return ParquetEncoding.Plain;
        }

        int size = DeltaByteArrays.SizePrefixes(prefixes, suffixes, rest);
        if (size > most)
        {
            return ParquetEncoding.Plain;
        }

        _encoded.Clear();
        DeltaByteArrays.EncodePrefixes(data, lengths, prefixes, suffixes, _encoded.Reserve(size));
        return ParquetEncoding.DeltaByteArray;
    }

    /// <summary>The checksum of a page whose bytes past its header are <paramref name="levels"/> then <paramref name="stored"/>.</summary>
    private int Checksum(ReadOnlySpan<byte> levels, ReadOnlySpan<byte> stored)
    {
        Crc32 crc = _crc ??= new Crc32();
        crc.Append(levels);
        crc.Append(stored);
        uint hash = crc.GetCurrentHashAsUInt32();
        crc.Reset();
        return unchecked((int)hash);
    }

    /// <summary>
    /// The chunk's first data page's header, which starts at <paramref name="start"/> in the file: with
    /// an extension, when a page of the chunk is aligned, as long as brings the place the pages were
    /// laid out from to a 64-byte boundary.
    /// </summary>
    private void WriteFirstHeader(long start)
    {
        _firstHeader.Clear();
        if (_pages.Count == 0)
        {
            return;
        }

        if (Encryptor is { } encryptor)
        {
            _chunkUncompressed += EncryptHeader(encryptor, _first, Encryption.ModuleType.DataPageHeader, 0, _firstHeader);
            return;
        }

        ThriftCompactWriter writer = new(_firstHeader);
        _first.Write(ref writer, _aligned ? Padding(_first, start - _origin, 0) : default);
        writer.Flush();
        _chunkUncompressed += _firstHeader.Length;
    }

    /// <summary>The dictionary page, when a data page used the dictionary: the values coded until the last such page.</summary>
    private void WriteDictionaryPage(long offset)
    {
        _dictionaryPage.Clear();
        if (_pagesBy[(int)ParquetEncoding.RleDictionary] == 0)
        {
            return;
        }

        ReadOnlySpan<byte> values = _entries.WrittenSpan[.._frozenBytes];

        // A dictionary page has no flag that says it is stored as it is: under a codec it is
        // compressed whatever it saves.
        ReadOnlySpan<byte> stored = _codec == CompressionCodec.Uncompressed ? values : Compress(values);
        PageHeader header = new()
        {
            Type = PageType.DictionaryPage,
            UncompressedPageSize = values.Length,
            CompressedPageSize = stored.Length,
            ValueCount = _frozenEntries,
            Encoding = ParquetEncoding.Plain,
        };
        if (WriteChecksums)
        {
            header.HasCrc = true;
            header.Crc = Checksum(default, stored);
        }

        if (Encryptor is { } encryptor)
        {
            header.CompressedPageSize = stored.Length + encryptor.Overhead(Encryption.ModuleType.DictionaryPage);
            int headerBytes = EncryptHeader(encryptor, header, Encryption.ModuleType.DictionaryPageHeader, -1, _dictionaryPage);
            EncryptBody(encryptor, default, stored, Encryption.ModuleType.DictionaryPage, -1, _dictionaryPage);
            _chunkUncompressed += headerBytes + values.Length;
            return;
        }

        // Its values start on a 64-byte boundary when they are stored as they are.
        bool aligned = AlignUncompressedPages && _codec == CompressionCodec.Uncompressed && !values.IsEmpty;
        ThriftCompactWriter writer = new(_dictionaryPage);
        header.Write(ref writer, aligned ? Padding(header, offset, 0) : default);
        writer.Flush();
        _chunkUncompressed += _dictionaryPage.Length + values.Length;
        _dictionaryPage.Write(stored);
    }

    private ReadOnlySpan<byte> Compress(ReadOnlySpan<byte> body)
    {
        _compressed.Clear();
        Span<byte> destination = _compressed.GetSpan(PageCodecs.MaxCompressedLength(_codec, body.Length));
        return destination[..CompressInto(body, destination)];
    }

    /// <summary>Compresses <paramref name="body"/> into <paramref name="destination"/> by the column's codec, on any thread; the bytes it wrote.</summary>
    private int CompressInto(ReadOnlySpan<byte> body, Span<byte> destination)
    {
        ZstdFrameEncoder? zstd = _codec == CompressionCodec.Zstd ? _compressors!.Rent() : null;
        try
        {
            return PageCodecs.Compress(_codec, _level, body, destination, zstd);
        }
        finally
        {
            if (zstd is not null)
            {
                _compressors!.Return(zstd);
            }
        }
    }

    /// <summary>
    /// Stores the pages compressing ahead into the chunk, in their order: those done, and when
    /// <paramref name="steal"/> those no lane has begun, compressed here, up to the first that is
    /// neither. That one is returned, null when every page is stored: a lane's still running, or, not
    /// stealing, one no lane has begun.
    /// </summary>
    private PendingPage? StoreSettled(bool steal)
    {
        while (_pending.Count > 0)
        {
            PendingPage page = _pending.Peek();
            if (!(steal ? page.TryComplete() : page.Done))
            {
                return page;
            }

            _pending.Dequeue();
            _pendingBound -= page.Bound;
            try
            {
                page.Error?.Throw();
                Store(page.Header, page.Levels, page.Stored, page.Compressed, page.Crc, page.Tally);
            }
            finally
            {
                page.Dispose();
            }
        }

        return null;
    }

    /// <summary>
    /// A data page whose bytes compress on a lane while its column encodes the pages after it, then go
    /// into the chunk in their turn: its levels and its bytes copied out of the column's buffers,
    /// which the next page takes, into a block of its own, and its levels and compressed bytes side
    /// by side in another, which its checksum covers in one pass.
    /// </summary>
    private sealed class PendingPage : LaneWork, IDisposable
    {
        /// <summary>The most bytes a page's header takes, its alignment's extension included.</summary>
        private const int HeaderBound = 256;

        private readonly ColumnChunkWriter _writer;
        private readonly BlockOwner _source;
        private readonly BlockOwner _target;
        private readonly int _levels;
        private readonly int _input;
        private int _stored;

        internal PendingPage(ColumnChunkWriter writer, PageLanes lanes, PageHeader header, ReadOnlySpan<byte> levels, ReadOnlySpan<byte> input, PageTally tally)
            : base(lanes)
        {
            _writer = writer;
            Header = header;
            Tally = tally;
            _levels = levels.Length;
            _input = input.Length;
            int bound = PageCodecs.MaxCompressedLength(writer._codec, input.Length);
            _source = writer._account.Rent(Math.Max(1, _levels + _input), 64);
            try
            {
                _target = writer._account.Rent(_levels + bound, 64);
            }
            catch
            {
                _source.Dispose();
                throw;
            }

            levels.CopyTo(_source.WritableSpan);
            input.CopyTo(_source.WritableSpan[_levels..]);

            // A v2 page's values are stored as they are when the codec saves too little, a v1 page's
            // compressed whatever it saves.
            Bound = HeaderBound + _levels + (header.Type == PageType.DataPage ? bound : _input);
        }

        internal PageHeader Header { get; }

        internal PageTally Tally { get; }

        /// <summary>The most bytes the page adds to its chunk.</summary>
        internal long Bound { get; }

        /// <summary>Whether the page's values are stored compressed.</summary>
        internal bool Compressed { get; private set; }

        /// <summary>The CRC-32 of the levels and bytes stored, when the column writes checksums.</summary>
        internal int Crc { get; private set; }

        internal ReadOnlySpan<byte> Levels => _source.WritableSpan[.._levels];

        internal ReadOnlySpan<byte> Stored => Compressed ? _target.WritableSpan.Slice(_levels, _stored) : _source.WritableSpan.Slice(_levels, _input);

        /// <summary>The page let go: its blocks back now, or by its lane as it finishes (<see cref="Discard"/>).</summary>
        public void Dispose()
        {
            if (Abandon())
            {
                _source.Dispose();
                _target.Dispose();
            }
        }

        protected override void Discard()
        {
            _source.Dispose();
            _target.Dispose();
        }

        protected override void Run()
        {
            Span<byte> source = _source.WritableSpan;
            Span<byte> target = _target.WritableSpan;
            int size = _writer.CompressInto(source.Slice(_levels, _input), target[_levels..]);
            Compressed = Header.Type == PageType.DataPage || Pays(size, _input);
            _stored = Compressed ? size : _input;
            if (_writer.WriteChecksums)
            {
                if (Compressed)
                {
                    source[.._levels].CopyTo(target);
                }

                Crc = unchecked((int)Crc32.HashToUInt32((Compressed ? target : source)[..(_levels + _stored)]));
            }
        }
    }

    /// <summary>The values of the rows that hold one, in their PLAIN form, appended to <paramref name="target"/>.</summary>
    private void StageValues(CanonicalArena arena, CanonicalNode node, int start, int count, int values, BlockBytes target)
    {
        bool dense = values == count;
        int first = _pageRows;
        switch (_column.Conversion)
        {
            case ValueConversion.Null:
                return;
            case ValueConversion.Bool:
                StageBits(node, start, count, dense, first);
                return;
            case ValueConversion.ByteArray:
                if (_stagedLengths is { } lengths && target == _values)
                {
                    StageTexts(node, start, count, values, dense, first, lengths);
                    return;
                }

                StageBytes(node, start, count, dense, first, target);
                return;
            case ValueConversion.Same:
                int width = _column.ValueWidth;

                // A fixed-size list's rows are its elements', back to back, from its own row on.
                ReadOnlySpan<byte> all = _column.FixedElements
                    ? arena.GetNode(EncodedForms.Canonical(arena, node.ElementsIndex)).Values.Span
                    : node.Values.Span;
                ReadOnlySpan<byte> source = all.Slice(start * width, count * width);
                if (dense)
                {
                    target.Write(source);
                }
                else
                {
                    Compact(source, width, first, count, target.Reserve(values * width));
                }

                return;
            default:
                StageConverted(node, start, count, dense, first, values, target);
                return;
        }
    }

    /// <summary>The page's validity from row <paramref name="first"/>, a word of 64 rows at a time, <paramref name="count"/> rows of it.</summary>
    private Span<ulong> ValidWords(int first, int count)
    {
        Span<ulong> mask = _mask.AsSpan(0, (count + 63) >> 6);
        for (int k = 0; k < mask.Length; k++)
        {
            mask[k] = BitWords.Load(_validity, first + (k << 6));
        }

        if ((count & 63) != 0)
        {
            mask[^1] &= BitWords.Mask(count & 63);
        }

        return mask;
    }

    /// <summary>The rows <paramref name="mask"/>'s words set.</summary>
    private static int SetBits(ReadOnlySpan<ulong> mask)
    {
        int set = 0;
        foreach (ulong word in mask)
        {
            set += BitOperations.PopCount(word);
        }

        return set;
    }

    /// <summary>
    /// Throws unless the source holds the rows it is read for and the destination the values they make: checked once a call,
    /// since the copies after it read and write without a bound.
    /// </summary>
    private static void RequireRoom(long source, long read, long made, long room)
    {
        if (source < read || made > room)
        {
            throw new InvalidOperationException(
                $"A page's values do not fit: {source} source units for {read} read, {made} values for room of {room}.");
        }
    }

    /// <summary>
    /// The values of <paramref name="source"/> whose rows the page's validity sets from
    /// <paramref name="first"/>, packed into <paramref name="destination"/>: by the core's
    /// compressing kernels at the widths they take, one to eight bytes and sixteen; at the others,
    /// each word's set bits walked, a value copied for each.
    /// </summary>
    private void Compact(ReadOnlySpan<byte> source, int width, int first, int count, Span<byte> destination)
    {
        Span<ulong> mask = ValidWords(first, count);
        RequireRoom(source.Length, (long)count * width, SetBits(mask), destination.Length / width);
        switch (width)
        {
            case 1:
                MaskFilter.Compress(source, mask, destination);
                return;
            case 2:
                MaskFilter.Compress(MemoryMarshal.Cast<byte, ushort>(source), mask, MemoryMarshal.Cast<byte, ushort>(destination));
                return;
            case 4:
                MaskFilter.Compress(MemoryMarshal.Cast<byte, uint>(source), mask, MemoryMarshal.Cast<byte, uint>(destination));
                return;
            case 8:
                MaskFilter.Compress(MemoryMarshal.Cast<byte, ulong>(source), mask, MemoryMarshal.Cast<byte, ulong>(destination));
                return;
            case 16:
                MaskFilter.CompressPairs(MemoryMarshal.Cast<byte, ulong>(source), mask, MemoryMarshal.Cast<byte, ulong>(destination));
                return;
        }

        ref byte from = ref MemoryMarshal.GetReference(source);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        nuint at = 0;
        for (int w = 0; w < mask.Length; w++)
        {
            ulong word = mask[w];
            while (word != 0)
            {
                nuint row = (nuint)((w << 6) + BitOperations.TrailingZeroCount(word));
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref into, at), ref Unsafe.Add(ref from, row * (nuint)width), (uint)width);
                at += (nuint)width;
                word &= word - 1;
            }
        }
    }

    /// <summary>
    /// The bits of the rows that hold a boolean appended to the page's: those of the rows the validity sets packed a
    /// word of rows at a time, then copied after the bits before them.
    /// </summary>
    private void StageBits(CanonicalNode node, int start, int count, bool dense, int first)
    {
        ReadOnlySpan<byte> bits = node.Bits.Span;
        int offset = node.BitOffset + start;
        int needed = (_boolBits + count + 7) / 8;
        if (_values.Length < needed)
        {
            _values.Reserve(needed - _values.Length).Clear();
        }

        Span<byte> destination = _values.WrittenSpan;
        if (dense)
        {
            BitmapKernels.CopyRange(bits, offset, destination, _boolBits, count);
            _boolBits += count;
            return;
        }

        Span<ulong> mask = ValidWords(first, count);
        Span<byte> packed = MemoryMarshal.AsBytes((_packed ??= new ulong[_mask.Length]).AsSpan(0, mask.Length));
        packed.Clear();
        MaskFilter.Bits(bits, offset, count, mask, packed);
        int kept = 0;
        foreach (ulong word in mask)
        {
            kept += BitOperations.PopCount(word);
        }

        BitmapKernels.CopyRange(packed, 0, destination, _boolBits, kept);
        _boolBits += kept;
    }

    /// <summary>
    /// The values of the rows that hold one, PLAIN: each its length's four little-endian bytes, then
    /// its own, into one reservation of their whole size.
    /// </summary>
    /// <remarks>
    /// A view of a value it holds inline is that value's PLAIN form already, its length then its
    /// bytes, so it is copied whole, one vector a value; the vector's bytes past the value fall where
    /// the next value goes, or past the reservation's end, in room taken for them. A value held out
    /// of line is copied from its buffer, which <see cref="ViewValues"/> resolves and checks.
    /// </remarks>
    private void StageBytes(CanonicalNode node, int start, int count, bool dense, int first, BlockBytes target)
    {
        const int ViewSize = CanonicalSupport.ViewSize;
        ReadOnlySpan<byte> raw = node.Views.Span.Slice(start * ViewSize, count * ViewSize);
        long bytes = 0;
        for (int row = 0; row < count; row++)
        {
            if (dense || CanonicalSupport.BitAt(_validity, first + row))
            {
                bytes += sizeof(int) + (long)BinaryPrimitives.ReadUInt32LittleEndian(raw[(row * ViewSize)..]);
            }
        }

        RequirePageRoom(bytes);
        ViewValues views = new(node);
        Span<byte> into = target.GetSpan((int)bytes + Vector128<byte>.Count);
        ref byte to = ref MemoryMarshal.GetReference(into);
        ref byte view = ref MemoryMarshal.GetReference(raw);
        int at = 0;
        for (int row = 0; row < count; row++)
        {
            if (!dense && !CanonicalSupport.BitAt(_validity, first + row))
            {
                continue;
            }

            ref byte here = ref Unsafe.Add(ref view, row * ViewSize);
            uint size = Unsafe.ReadUnaligned<uint>(ref here);
            if (size <= CanonicalSupport.MaxInlineViewLength)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref to, at), Unsafe.ReadUnaligned<Vector128<byte>>(ref here));
            }
            else
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref to, at), size);
                views.At(start + row).CopyTo(into[(at + sizeof(int))..]);
            }

            at += sizeof(int) + (int)size;
        }

        target.Advance((int)bytes);
    }

    /// <summary>
    /// The byte arrays of the rows that hold one, back to back into the page's values, and their lengths into
    /// <paramref name="lengths"/>: read from the views first, then what the copies of the values go by.
    /// </summary>
    private void StageTexts(CanonicalNode node, int start, int count, int values, bool dense, int first, BlockBytes lengths)
    {
        const int ViewSize = CanonicalSupport.ViewSize;
        ReadOnlySpan<byte> raw = node.Views.Span.Slice(start * ViewSize, count * ViewSize);
        ReadOnlySpan<ulong> mask = dense ? default : ValidWords(first, count);
        int made = dense ? count : SetBits(mask);
        RequireRoom(made, values, made, values);
        Span<int> sizes = MemoryMarshal.Cast<byte, int>(lengths.GetSpan(values * sizeof(int)))[..values];
        ref byte view = ref MemoryMarshal.GetReference(raw);
        ref int size = ref MemoryMarshal.GetReference(sizes);
        long bytes = 0;
        if (dense)
        {
            for (int row = 0; row < count; row++)
            {
                uint length = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref view, row * ViewSize));
                Unsafe.Add(ref size, row) = (int)length;
                bytes += length;
            }
        }
        else
        {
            int next = 0;
            for (int w = 0; w < mask.Length; w++)
            {
                for (ulong word = mask[w]; word != 0; word &= word - 1)
                {
                    int row = (w << 6) + BitOperations.TrailingZeroCount(word);
                    uint length = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref view, row * ViewSize));
                    Unsafe.Add(ref size, next++) = (int)length;
                    bytes += length;
                }
            }
        }

        RequirePageRoom(StagedBytes + bytes + ((long)values * sizeof(int)));
        ViewValues views = new(node);
        ReadOnlySpan<VortexBuffer> buffers = node.DataBuffers;
        ReadOnlySpan<byte> heap = buffers.Length == 1 ? buffers[0].Span : default;
        Span<byte> into = _values.GetSpan((int)bytes + ShortText);
        int at = 0;
        if (dense)
        {
            for (int row = 0; row < count; row++)
            {
                int length = Unsafe.Add(ref size, row);
                CopyText(views, heap, ref Unsafe.Add(ref view, row * ViewSize), start + row, length, into[at..]);
                at += length;
            }
        }
        else
        {
            int next = 0;
            for (int w = 0; w < mask.Length; w++)
            {
                for (ulong word = mask[w]; word != 0; word &= word - 1)
                {
                    int row = (w << 6) + BitOperations.TrailingZeroCount(word);
                    int length = Unsafe.Add(ref size, next++);
                    CopyText(views, heap, ref Unsafe.Add(ref view, row * ViewSize), start + row, length, into[at..]);
                    at += length;
                }
            }
        }

        lengths.Advance(values * sizeof(int));
        _values.Advance((int)bytes);
    }

    /// <summary>The bytes a value of up to as many is copied with whatever its length, those past it where the next goes or in the page's slack.</summary>
    private const int ShortText = 64;

    /// <summary>
    /// Copies the value of <paramref name="length"/> bytes that <paramref name="view"/>, row <paramref name="row"/>'s, holds or
    /// names, to the start of <paramref name="into"/>, which has <see cref="ShortText"/> bytes and the value's at least.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyText(scoped in ViewValues views, ReadOnlySpan<byte> heap, ref byte view, int row, int length, Span<byte> into)
    {
        ref byte to = ref MemoryMarshal.GetReference(into);
        if (length <= CanonicalSupport.MaxInlineViewLength)
        {
            Unsafe.WriteUnaligned(ref to, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref view, sizeof(int))));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref to, sizeof(ulong)), Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref view, sizeof(int) + sizeof(ulong))));
            return;
        }

        uint buffer = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref view, 8));
        uint offset = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref view, 12));
        if (length <= ShortText && buffer == 0 && offset + (long)ShortText <= heap.Length)
        {
            ref byte from = ref Unsafe.Add(ref MemoryMarshal.GetReference(heap), (nint)offset);
            Unsafe.WriteUnaligned(ref to, Unsafe.ReadUnaligned<Vector256<byte>>(ref from));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref to, 32), Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref from, 32)));
            return;
        }

        views.At(row).CopyTo(into);
    }

    /// <summary>
    /// The valid ones of <paramref name="source"/>, every one when <paramref name="dense"/>, widened to 32 bits into
    /// <paramref name="into"/>, the validity read from bit <paramref name="first"/>; the values written. A switch of the
    /// conversion and a test a row took 14.9 ms to write a million rows of four narrow columns.
    /// </summary>
    private int Widen<T>(ReadOnlySpan<T> source, bool dense, int first, Span<int> into)
        where T : unmanaged, IBinaryInteger<T>
    {
        if (dense && into.Length < source.Length)
        {
            RequireRoom(source.Length, source.Length, source.Length, into.Length);
        }

        if (!dense && !Bmi1.X64.IsSupported)
        {
            // Without BMI1 a set bit's index and its clearing take more than a row's test: a row at a time.
            int at = 0;
            for (int row = 0; row < source.Length; row++)
            {
                if (CanonicalSupport.BitAt(_validity, first + row))
                {
                    into[at++] = int.CreateTruncating(source[row]);
                }
            }

            return at;
        }

        if (!dense)
        {
            // The rows that hold one, each validity word's set bits walked.
            Span<ulong> mask = ValidWords(first, source.Length);
            RequireRoom(source.Length, source.Length, SetBits(mask), into.Length);
            ref T value = ref MemoryMarshal.GetReference(source);
            ref int target = ref MemoryMarshal.GetReference(into);
            int at = 0;
            for (int w = 0; w < mask.Length; w++)
            {
                for (ulong word = mask[w]; word != 0; word &= word - 1)
                {
                    Unsafe.Add(ref target, at++) = int.CreateTruncating(Unsafe.Add(ref value, (w << 6) + BitOperations.TrailingZeroCount(word)));
                }
            }

            return at;
        }

        int i = 0;
        if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated)
        {
            // Sixteen values a step, as 128-bit vectors are the machine's widest, as on ARM64: widened twice, or once.
            ref T from = ref MemoryMarshal.GetReference(source);
            ref int to = ref MemoryMarshal.GetReference(into);
            for (; i <= source.Length - 16; i += 16)
            {
                ref byte at = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref from, i));
                if (Unsafe.SizeOf<T>() == 1)
                {
                    Vector128<byte> bytes = Vector128.LoadUnsafe(ref at);
                    (Vector128<short> low, Vector128<short> high) = typeof(T) == typeof(sbyte)
                        ? Vector128.Widen(bytes.AsSByte())
                        : (Vector128.WidenLower(bytes).AsInt16(), Vector128.WidenUpper(bytes).AsInt16());
                    Store(ref to, i, low, typeof(T) == typeof(sbyte));
                    Store(ref to, i + 8, high, typeof(T) == typeof(sbyte));
                }
                else
                {
                    Store(ref to, i, Vector128.LoadUnsafe(ref at).AsInt16(), typeof(T) == typeof(short));
                    Store(ref to, i + 8, Vector128.LoadUnsafe(ref at, 16).AsInt16(), typeof(T) == typeof(short));
                }
            }

            static void Store(ref int to, int at, Vector128<short> values, bool signed)
            {
                if (signed)
                {
                    Vector128.WidenLower(values).StoreUnsafe(ref to, (nuint)at);
                    Vector128.WidenUpper(values).StoreUnsafe(ref to, (nuint)(at + 4));
                }
                else
                {
                    Vector128.WidenLower(values.AsUInt16()).AsInt32().StoreUnsafe(ref to, (nuint)at);
                    Vector128.WidenUpper(values.AsUInt16()).AsInt32().StoreUnsafe(ref to, (nuint)(at + 4));
                }
            }
        }

        if (Avx2.IsSupported)
        {
            ref T from = ref MemoryMarshal.GetReference(source);
            ref int to = ref MemoryMarshal.GetReference(into);
            for (; i <= source.Length - 8; i += 8)
            {
                ref byte at = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref from, i));
                Vector256<int> wide = typeof(T) == typeof(sbyte) ? Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<long>(ref at)).AsSByte())
                    : typeof(T) == typeof(byte) ? Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<long>(ref at)).AsByte())
                    : typeof(T) == typeof(short) ? Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref at).AsInt16())
                    : Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref at).AsUInt16());
                wide.StoreUnsafe(ref to, (nuint)i);
            }
        }

        for (; i < source.Length; i++)
        {
            into[i] = int.CreateTruncating(source[i]);
        }

        return source.Length;
    }

    private void StageConverted(CanonicalNode node, int start, int count, bool dense, int first, int values, BlockBytes target)
    {
        int width = _column.ValueWidth;
        switch (_column.Conversion)
        {
            case ValueConversion.WidenInt8:
            case ValueConversion.WidenInt16:
            case ValueConversion.WidenUInt8:
            case ValueConversion.WidenUInt16:
            {
                // The conversion chosen once, not a row at a time, and a dense run widened eight values a vector.
                Span<byte> destination = target.Reserve(values * width);
                ReadOnlySpan<byte> source = node.Values.Span;
                Span<int> into = MemoryMarshal.Cast<byte, int>(destination[..(values * sizeof(int))]);
                _ = _column.Conversion switch
                {
                    ValueConversion.WidenInt8 => Widen(MemoryMarshal.Cast<byte, sbyte>(source).Slice(start, count), dense, first, into),
                    ValueConversion.WidenInt16 => Widen(MemoryMarshal.Cast<byte, short>(source).Slice(start, count), dense, first, into),
                    ValueConversion.WidenUInt8 => Widen(source.Slice(start, count), dense, first, into),
                    _ => Widen(MemoryMarshal.Cast<byte, ushort>(source).Slice(start, count), dense, first, into),
                };
                return;
            }
            default:
                StageDecimals(node, start, count, dense, first, values, target, width);
                return;
        }
    }

    /// <summary>How a decimal's stored bytes become the column's.</summary>
    private enum DecimalForm : byte
    {
        /// <summary>The low bytes of a storage of at least sixteen, reversed in a register, its bytes past the value written over by the next.</summary>
        Shuffled,

        /// <summary>The low four bytes, little-endian, of a storage of at least four.</summary>
        Low4,

        /// <summary>The low eight bytes, little-endian, of a storage of at least eight.</summary>
        Low8,

        /// <summary>Sign-extended a byte at a time, then reversed or not: a storage narrower than the column, or a value past sixteen bytes.</summary>
        Bytes,
    }

    /// <summary>
    /// Decimals of the rows that hold one, as the column's physical type wants them: an INT32's or an INT64's little-endian
    /// bytes, or a FIXED_LEN_BYTE_ARRAY's big-endian ones, read from the node's storage, whose width is at least the
    /// precision's. The form is chosen once for the rows, and the rows that hold one walked a validity word at a time.
    /// </summary>
    private void StageDecimals(CanonicalNode node, int start, int count, bool dense, int first, int values, BlockBytes target, int width)
    {
        int stored = DecimalStorage.ByteWidth(node.Storage);
        bool bigEndian = _column.Conversion == ValueConversion.DecimalToBigEndian;
        DecimalForm form = bigEndian
            ? stored >= 16 && width <= 16 && (Ssse3.IsSupported || System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported) ? DecimalForm.Shuffled : DecimalForm.Bytes
            : width == 4 && stored >= 4 ? DecimalForm.Low4 : width == 8 && stored >= 8 ? DecimalForm.Low8 : DecimalForm.Bytes;

        // The value's bytes last first; a byte past them takes any, written over by the next value or in the slack.
        Vector128<byte> order = default;
        if (form == DecimalForm.Shuffled)
        {
            Span<byte> reversed = stackalloc byte[16];
            for (int k = 0; k < 16; k++)
            {
                reversed[k] = (byte)(k < width ? width - 1 - k : 0);
            }

            order = Vector128.Create<byte>(reversed);
        }

        int bytes = values * width;
        Span<byte> destination = target.GetSpan(bytes + Vector128<byte>.Count);
        ReadOnlySpan<byte> rows = node.Values.Span[(start * stored)..];
        RequireRoom(rows.Length, (long)count * stored, dense ? count : SetBits(ValidWords(first, count)), values);
        ref byte from = ref MemoryMarshal.GetReference(rows);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        Span<byte> wide = stackalloc byte[32];
        nuint at = 0;
        if (dense)
        {
            for (int row = 0; row < count; row++)
            {
                PutDecimal(form, ref Unsafe.Add(ref from, (nuint)row * (nuint)stored), ref Unsafe.Add(ref into, at), stored, width, bigEndian, order, wide);
                at += (nuint)width;
            }
        }
        else
        {
            Span<ulong> mask = ValidWords(first, count);
            for (int w = 0; w < mask.Length; w++)
            {
                for (ulong word = mask[w]; word != 0; word &= word - 1)
                {
                    nuint row = (nuint)((w << 6) + BitOperations.TrailingZeroCount(word));
                    PutDecimal(form, ref Unsafe.Add(ref from, row * (nuint)stored), ref Unsafe.Add(ref into, at), stored, width, bigEndian, order, wide);
                    at += (nuint)width;
                }
            }
        }

        target.Advance(bytes);
    }

    /// <summary>One decimal's stored bytes at <paramref name="value"/> as the column's at <paramref name="into"/>, in <paramref name="form"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PutDecimal(DecimalForm form, ref byte value, ref byte into, int stored, int width, bool bigEndian, Vector128<byte> order, Span<byte> wide)
    {
        switch (form)
        {
            case DecimalForm.Shuffled:
                Unsafe.WriteUnaligned(ref into, Vector128.ShuffleNative(Unsafe.ReadUnaligned<Vector128<byte>>(ref value), order));
                return;
            case DecimalForm.Low4:
                Unsafe.WriteUnaligned(ref into, Unsafe.ReadUnaligned<uint>(ref value));
                return;
            case DecimalForm.Low8:
                Unsafe.WriteUnaligned(ref into, Unsafe.ReadUnaligned<ulong>(ref value));
                return;
            default:
                ReadOnlySpan<byte> bytes = MemoryMarshal.CreateReadOnlySpan(ref value, stored);
                wide.Fill((bytes[^1] & 0x80) != 0 ? (byte)0xFF : (byte)0);
                bytes.CopyTo(wide);
                Span<byte> to = MemoryMarshal.CreateSpan(ref into, width);
                if (bigEndian)
                {
                    for (int b = 0; b < width; b++)
                    {
                        to[b] = wide[width - 1 - b];
                    }
                }
                else
                {
                    wide[..width].CopyTo(to);
                }

                return;
        }
    }

    /// <summary>What a page's codes come to.</summary>
    private enum Coding : byte
    {
        /// <summary>The page is its codes.</summary>
        Codes,

        /// <summary>This page is PLAIN, and the chunk's later pages may still be codes.</summary>
        Plain,

        /// <summary>The dictionary stops here: this page and the chunk's later ones are PLAIN.</summary>
        Fallback,
    }
}

/// <summary>A closed column chunk: where it goes, and what its metadata says of it.</summary>
/// <param name="Offset">Where the chunk starts: its dictionary page, or its first data page.</param>
/// <param name="DataPageOffset">Where its first data page starts.</param>
/// <param name="DictionaryPageOffset">Where its dictionary page starts, or -1.</param>
/// <param name="Rows">Its rows.</param>
/// <param name="Entries">Its entries, the values its levels count: its rows, unless it is nested.</param>
/// <param name="Nulls">Its entries without a value.</param>
/// <param name="UncompressedSize">Its pages' bytes, headers included, before compression.</param>
/// <param name="CompressedSize">Its bytes in the file.</param>
/// <param name="Encodings">The encodings its pages use, a bit per encoding.</param>
/// <param name="Statistics">Its bounds and counts, and its pages'.</param>
/// <param name="Pages">Where each data page lies, for the offset index.</param>
/// <param name="PagesByEncoding">Per encoding, the data pages that took it.</param>
/// <param name="Sizes">Its size statistics, where the column has any.</param>
/// <param name="DataPageType">The type of its data pages, v1 or v2.</param>
internal sealed record ChunkResult(
    long Offset,
    long DataPageOffset,
    long DictionaryPageOffset,
    long Rows,
    long Entries,
    long Nulls,
    long UncompressedSize,
    long CompressedSize,
    uint Encodings,
    WrittenStatistics Statistics,
    PageLocation[] Pages,
    int[] PagesByEncoding,
    ChunkSizes? Sizes,
    PageType DataPageType);
