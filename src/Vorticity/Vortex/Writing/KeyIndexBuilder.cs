using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Indexes;
using Vorticity.Types;

namespace Vorticity.Writing;

/// <summary>One locating run, as its payloads and its segment table.</summary>
internal sealed record KeyRun(
    int FirstBlock, int BlockCount, long Entries, List<KeySegment> Segments, List<PendingPayload> Payloads);

/// <summary>
/// Builds one column's postings or sorted runs, chunk by chunk. Positions are relative to the run:
/// a block id counts from the run's first block, a row from its first row.
/// </summary>
internal sealed class KeyIndexBuilder : IndexBuilder
{
    private readonly bool _rows;
    private readonly KeyLayout _layout;
    private readonly bool _utf8;
    private readonly int _segmentEntries;
    private readonly bool _trigrams;
    private readonly bool _tokens;
    private readonly bool _fold;

    /// <summary>Whether the keys are the values' hashes, for hashed postings.</summary>
    private readonly bool _hashed;

    /// <summary>The bytes of a fixed-width value, which a hashed builder's own keys do not share.</summary>
    private readonly int _valueWidth;

    /// <summary>Where a hashed builder hands its hashes when another object holds them, building nothing of its own; null to build.</summary>
    private readonly IHashTap? _tap;

    /// <summary>The blocks a hashed builder's place spans (<see cref="KeyRunOptions.HashedUnitBlocks"/>); one for every other.</summary>
    private readonly int _unitBlocks = 1;

    private readonly ChunkKeys _spare = new ChunkKeys();
    /// <summary>Per key id, the last block it was noted in, -1 for none: an array grown by doubling, read and set by reference.</summary>
    private int[] _lastBlock = [];
    private ChunkKeys _table;
    private long _row;
    private int _block;

    /// <summary>Set <c>rows</c> for sorted runs, which hold every row, rather than postings.</summary>
    internal KeyIndexBuilder(bool rows, KeyLayout layout, bool utf8, int segmentEntries = KeyRunOptions.DefaultSegmentEntries)
    {
        _table = new ChunkKeys();
        _rows = rows;
        _layout = layout;
        _utf8 = utf8;
        _segmentEntries = segmentEntries;
        _valueWidth = layout.Width;
    }

    /// <summary>
    /// A hashed postings builder: the keys are the XXH3-64 of each value's bytes in
    /// <paramref name="values"/>, the bytes a Bloom filter hashes, so a probe hashes a literal as
    /// both do; each distinct (hash, unit) pair is an entry, a unit <paramref name="unitBlocks"/> blocks from block 0 on
    /// (spec C, 5). With <paramref name="tap"/>, each value's hash and unit go there as the rows come, and the builder writes
    /// nothing.
    /// </summary>
    internal static KeyIndexBuilder ForHashes(KeyLayout values, int segmentEntries, IHashTap? tap = null, int unitBlocks = 1) =>
        new KeyIndexBuilder(values, segmentEntries, tap, unitBlocks);

    private KeyIndexBuilder(KeyLayout values, int segmentEntries, IHashTap? tap, int unitBlocks)
    {
        _tap = tap;
        _unitBlocks = Math.Max(unitBlocks, 1);
        _table = new ChunkKeys();
        _rows = false;
        _layout = KeyRunOptions.HashedLayout;
        _utf8 = false;
        _segmentEntries = segmentEntries;
        _hashed = true;
        _valueWidth = values.Width;
    }

    /// <summary>
    /// A trigram postings builder: the keys are every byte trigram of every value, typed
    /// <c>binary</c> because a trigram may cut a UTF-8 code point in two.
    /// </summary>
    internal static KeyIndexBuilder ForTrigrams(bool fold, int segmentEntries) =>
        new KeyIndexBuilder(fold, segmentEntries, tokens: false);

    /// <summary>
    /// A token postings builder (spec G, 6): the keys are the words of every value (<see cref="Indexes.Tokens"/>), typed
    /// <c>binary</c> as trigrams are, a word cut to its first bytes possibly cutting a code point.
    /// </summary>
    internal static KeyIndexBuilder ForTokens(bool fold, int segmentEntries) =>
        new KeyIndexBuilder(fold, segmentEntries, tokens: true);

    private KeyIndexBuilder(bool fold, int segmentEntries, bool tokens)
    {
        _table = new ChunkKeys();
        _rows = false;
        _layout = new KeyLayout(KeyShape.Bytes, 0, default);
        _utf8 = false;
        _segmentEntries = segmentEntries;
        _trigrams = !tokens;
        _tokens = tokens;
        _fold = fold;
    }

    /// <summary>Whether the builder hands its hashes to a tap and writes nothing.</summary>
    internal bool Taps => _tap is not null;

    /// <summary>The blocks a place spans: a unit of hashed postings' (<see cref="KeyRunOptions.HashedUnitBlocks"/>), one otherwise.</summary>
    internal int UnitBlocks => _unitBlocks;

    internal string Kind => _trigrams ? IndexKinds.PostingsNgram3
        : _tokens ? IndexKinds.PostingsTokens
        : _hashed ? IndexKinds.PostingsHashed : _rows ? IndexKinds.SortedRuns : IndexKinds.PostingsBlocks;

    /// <summary>Whether trigrams or tokens are ASCII-lower-cased.</summary>
    internal bool CaseInsensitive => _fold;

    /// <summary>The runs the merge produced when the data ended, in block order.</summary>
    internal List<KeyRun> Runs { get; } = [];

    /// <summary>Where chunk runs wait for the merge; set by the index writer.</summary>
    internal RunScratch? Scratch { get; set; }

    /// <summary>Rows per block, 0 when the caller's batches are the blocks; set by the index writer.</summary>
    internal long BlockRows { get; set; }

    /// <summary>The row span above which the rows are written at 64 bits; set by the index writer.</summary>
    internal long WideRowsAbove { get; set; } = uint.MaxValue;

    /// <summary>The rows the file is bounded by, 0 when unknown: what hashed postings size their buckets by; set by the index writer.</summary>
    internal long ExpectedRows { get; set; }

    /// <summary>
    /// The writer's means of writing this builder's queued payloads now, for a builder the budget never gives up: hashed
    /// postings hand over each bucket's segments as they are cut, so their runs never wait whole in memory; null to queue
    /// every payload for the flush after the data.
    /// </summary>
    internal Func<IndexBuilder, CancellationToken, ValueTask>? Stream { get; set; }

    /// <summary>The session's lanes hashed postings read and sort their buckets ahead on, a bucket a lane; null to sort them one at a time.</summary>
    internal LaneBudget? Lanes { get; set; }

    /// <summary>
    /// Awaited on a lane's task, given the bucket, before a bucket is read back and sorted there: what a test holds those sorts
    /// by. Null but in tests.
    /// </summary>
    internal Func<int, Task>? BeforeSort { get; set; }

    /// <summary>The buckets read and sorted ahead of the one being fed, at most, each with buffers of its own.</summary>
    private const int BucketsAhead = 4;

    /// <summary>
    /// The bits of the table of trigrams a text column's values met lately, each held plus one with its id, 0 the empty slot:
    /// 512 KiB, kept from one batch to the next and emptied where a chunk's cut renumbers the keys carried.
    /// </summary>
    private const int RecentTrigramBits = 16;

    // The trigrams met lately and their ids, made at the first trigram; empty for a builder of other keys.
    private Block<ulong> _recentTrigrams;

    // A view's bytes, and the most of a value's it holds inside it.
    private const int ViewBytes = 16;
    private const int InlineBytes = 12;

    private readonly List<RawRun> _chunkRuns = [];

    // Hashed postings: the pairs in buckets of their hashes' high bits (see HashedBuckets), made with the first pair; the
    // pairs noted at the close of each block from _baseBlock on; and the chunks closed, the first's first block, the last's.
    private HashedBuckets? _buckets;
    private readonly List<long> _pairsAtBlockClose = [];
    private int _baseBlock;
    private int _chunks;
    private int _firstChunkBlock;
    private int _lastChunkBlock;
    private int _lastChunkBlocks;

    private HashedBuckets Buckets => _buckets ??= new HashedBuckets(ExpectedRows, BucketBits);

    /// <summary>The bits of a hash the buckets are told apart by, -1 for as many as <see cref="ExpectedRows"/> calls for; set by the index writer.</summary>
    internal int BucketBits { get; set; } = -1;

    /// <summary>
    /// Runs read from the file an append continues, merged in front of the chunk runs because the
    /// entry would otherwise hold more than <see cref="MaxRuns"/>.
    /// </summary>
    internal List<RawRun>? Absorbed { get; set; }

    /// <summary>Where <see cref="Absorbed"/> lives.</summary>
    internal RunScratch? AbsorbedScratch { get; set; }

    /// <summary>The most runs an entry keeps.</summary>
    internal const int MaxRuns = 4;

    internal int SegmentEntries => _segmentEntries;

    /// <summary>Whether the dtype can be keyed, and why not.</summary>
    internal static bool Supports(DType dtype, out KeyLayout layout, out bool utf8, out string? reason)
    {
        DType storage = dtype;
        while (storage.Kind == DTypeKind.Extension)
        {
            storage = storage.StorageType;
        }

        utf8 = storage.Kind == DTypeKind.Utf8;
        if (KeyLayout.TryOf(dtype, out layout))
        {
            reason = null;
            return true;
        }

        reason = storage.Kind == DTypeKind.Decimal
            ? "a decimal has no literal a filter could look up"
            : $"a locating index does not key a {storage.Kind} column";
        return false;
    }

    internal override void Accumulate(CanonicalArena arena, int nodeIndex, int start, int count)
    {
        long first = _row;
        _row += count;
        if (Abandoned is not null || count <= 0)
        {
            return;
        }

        CanonicalNode outer = arena.GetNode(nodeIndex);
        CanonicalNode node = outer;
        while (node.Kind == CanonicalKind.Extension)
        {
            node = arena.GetNode(node.StorageIndex);
        }

        ValidityMask own = ValidityMask.From(arena, node.Validity);
        ValidityMask wrapper = ValidityMask.From(arena, outer.Validity);
        if (own.AllInvalid || wrapper.AllInvalid)
        {
            return;
        }

        bool allValid = own.AllValid && wrapper.AllValid;
        int width = _valueWidth;
        if (_tokens)
        {
            if (node.Kind != CanonicalKind.VarBinView)
            {
                Abandon($"a token index needs text, and this column is {node.Kind}");
                return;
            }

            // Each word of each value, once a value: a word met twice in one value is one entry of its block anyway.
            Span<byte> word = stackalloc byte[Tokens.Longest];
            for (int row = start; row < start + count; row++)
            {
                if (allValid || (own.IsValid(row) && wrapper.IsValid(row)))
                {
                    ReadOnlySpan<byte> value = LiteralReader.ViewAt(node, row);
                    int at = 0;
                    while (Tokens.Next(value, ref at, _fold, word, out int length))
                    {
                        Note(word[..length], first + row - start);
                    }
                }
            }

            return;
        }

        if (_trigrams)
        {
            if (node.Kind != CanonicalKind.VarBinView)
            {
                Abandon($"a trigram index needs text, and this column is {node.Kind}");
                return;
            }

            // The trigram a window of three bytes rolled over the value, each byte folded once, and the id it was interned as
            // kept for the trigrams met lately: a value's words recur, and each recurring trigram was copied and looked up
            // in the chunk's keys again.
            Span<byte> trigram = stackalloc byte[Trigrams.Length];
            if (_recentTrigrams.IsEmpty)
            {
                _recentTrigrams = Blocks.RentCleared<ulong>(1 << RecentTrigramBits);
            }

            Span<ulong> recent = _recentTrigrams;
            for (int row = start; row < start + count; row++)
            {
                if (allValid || (own.IsValid(row) && wrapper.IsValid(row)))
                {
                    ReadOnlySpan<byte> value = LiteralReader.ViewAt(node, row);
                    if (value.Length < Trigrams.Length)
                    {
                        continue;
                    }

                    uint key = ((uint)Trigrams.Folded(value[0], _fold) << 8) | ((uint)Trigrams.Folded(value[1], _fold) << 16);
                    for (int i = Trigrams.Length - 1; i < value.Length; i++)
                    {
                        key = (key >> 8) | ((uint)Trigrams.Folded(value[i], _fold) << 16);
                        ref ulong met = ref recent[(int)((key * 0x9E37_79B1u) >> (32 - RecentTrigramBits))];
                        int id;
                        if ((uint)(met >> 32) == key + 1)
                        {
                            id = (int)(uint)met;
                        }
                        else
                        {
                            trigram[0] = (byte)key;
                            trigram[1] = (byte)(key >> 8);
                            trigram[2] = (byte)(key >> 16);
                            id = Intern(trigram);
                            met = ((ulong)(key + 1) << 32) | (uint)id;
                        }

                        NoteId(id, first + row - start);
                    }
                }
            }

            return;
        }

        switch (node.Kind)
        {
            case CanonicalKind.Primitive:
                ReadOnlySpan<byte> values = node.Values.Span;
                if (_hashed)
                {
                    // The rows hashed together, a batch at a time and in vectors for four- and eight-byte values, as a Bloom
                    // filter and a sheet hash theirs, where each row's bytes went through XXH3 alone.
                    // The block's unit and where its hashes go are the call's, taken once for its rows.
                    Span<ulong> hashes = stackalloc ulong[XxHash3Fixed.RowBatch];
                    uint unit = checked((uint)(_block / _unitBlocks));
                    IHashTap? tap = _tap;
                    HashedBuckets? buckets = tap is null ? Buckets : null;
                    for (int from = start; from < start + count; from += XxHash3Fixed.RowBatch)
                    {
                        int stop = Math.Min(from + XxHash3Fixed.RowBatch, start + count);
                        XxHash3Fixed.HashRows(values, width, from, stop, hashes);
                        for (int row = from; row < stop; row++)
                        {
                            if (allValid || (own.IsValid(row) && wrapper.IsValid(row)))
                            {
                                if (tap is null)
                                {
                                    buckets!.Note(hashes[row - from], unit);
                                }
                                else
                                {
                                    tap.Note(hashes[row - from], unit);
                                }
                            }
                        }
                    }

                    return;
                }

                for (int row = start; row < start + count; row++)
                {
                    if (allValid || (own.IsValid(row) && wrapper.IsValid(row)))
                    {
                        Note(values.Slice(row * width, width), first + row - start);
                    }
                }

                return;

            case CanonicalKind.Constant:
                // One key for every valid row, so its id is looked up once; a hash, once, noted in every block.
                int constant = -1;
                ulong constantHash = _hashed ? XxHash3.HashToUInt64(node.ConstantElement) : 0;
                for (int row = start; row < start + count; row++)
                {
                    if (own.IsValid(row) && wrapper.IsValid(row))
                    {
                        if (_hashed)
                        {
                            Hashed(constantHash);
                            continue;
                        }

                        if (constant < 0)
                        {
                            constant = Intern(node.ConstantElement);
                        }

                        NoteId(constant, first + row - start);
                    }
                }

                return;

            case CanonicalKind.VarBinView:
            {
                // The views and a lone data buffer read once for the rows, as LiteralReader.ViewAt reads a row's value,
                // where a row's went through the node's records for both.
                ReadOnlySpan<byte> views = node.Views.Span;
                ReadOnlySpan<byte> lone = node.DataBufferCount == 1 ? node.GetDataBuffer(0).Span : default;
                for (int row = start; row < start + count; row++)
                {
                    if (allValid || (own.IsValid(row) && wrapper.IsValid(row)))
                    {
                        ReadOnlySpan<byte> view = views.Slice(row * ViewBytes, ViewBytes);
                        int size = BinaryPrimitives.ReadInt32LittleEndian(view);
                        if (size <= InlineBytes)
                        {
                            Note(view.Slice(4, size), first + row - start);
                            continue;
                        }

                        int buffer = BinaryPrimitives.ReadInt32LittleEndian(view[8..]);
                        int offset = BinaryPrimitives.ReadInt32LittleEndian(view[12..]);
                        ReadOnlySpan<byte> data = buffer == 0 && node.DataBufferCount == 1 ? lone : node.GetDataBuffer(buffer).Span;
                        Note(data.Slice(offset, size), first + row - start);
                    }
                }

                return;
            }

            default:
                Abandon($"a locating index does not key a {node.Kind} column");
                return;
        }
    }

    /// <summary>
    /// Feeds encoded keys, one per row, for a composite key: the rows <paramref name="include"/>
    /// leaves out -- a null in the tuple -- are counted and not entries.
    /// </summary>
    internal void AccumulateEncoded(IEncodedKeys keys, ReadOnlySpan<bool> include)
    {
        long first = _row;
        _row += include.Length;
        if (Abandoned is not null)
        {
            return;
        }

        for (int row = 0; row < include.Length; row++)
        {
            if (include[row])
            {
                Note(keys.Row(row), first + row);
            }
        }
    }

    /// <summary>Counts rows that feed nothing, so the next rows keep their numbers.</summary>
    internal void Skip(int count) => _row += count;

    private void Note(ReadOnlySpan<byte> key, long row)
    {
        // Hashed postings place a value's hash at its block, once a block, in its bucket.
        if (_hashed)
        {
            Hashed(XxHash3.HashToUInt64(key));
            return;
        }

        NoteId(Intern(key), row);
    }

    /// <summary>A value's hash at the open block's unit: in its bucket, or to the tap.</summary>
    private void Hashed(ulong hash)
    {
        uint unit = checked((uint)(_block / _unitBlocks));
        if (_tap is { } tap)
        {
            tap.Note(hash, unit);
            return;
        }

        Buckets.Note(hash, unit);
    }

    /// <summary>The id of a value's key, its bytes: hashed postings place hashes in their buckets and intern none.</summary>
    private int Intern(ReadOnlySpan<byte> key) => _table.Intern(key);

    private void NoteId(int id, long row)
    {
        if (_rows)
        {
            _table.Note(id, row);
            return;
        }

        if ((uint)id >= (uint)_lastBlock.Length)
        {
            GrowLastBlocks(id);
        }

        ref int last = ref _lastBlock[id];
        if (last != _block)
        {
            last = _block;
            _table.Note(id, _block);
        }
    }

    /// <summary>Grows the last blocks to hold <paramref name="id"/>'s, by doubling, the new ones none (-1).</summary>
    private void GrowLastBlocks(int id)
    {
        int[] grown = new int[Math.Max(id + 1, Math.Max(_lastBlock.Length * 2, 256))];
        _lastBlock.CopyTo(grown, 0);
        grown.AsSpan(_lastBlock.Length).Fill(-1);
        _lastBlock = grown;
    }

    internal override void CloseBlock()
    {
        _block++;
        if (_hashed && _tap is null)
        {
            // A unit's pairs are told apart across its blocks: a hash is noted once a unit.
            HashedBuckets buckets = Buckets;
            if (_block % _unitBlocks == 0)
            {
                buckets.CloseBlock();
            }

            _pairsAtBlockClose.Add(buckets.Pairs);
        }
    }

    internal override void Start(int block, long row)
    {
        _block = block;
        _row = row;
        _baseBlock = block;
        _pairsAtBlockClose.Clear();
        _buckets?.CloseBlock();
    }

    /// <summary>Its chunk's keys are cut, spilled and queued as the chunk closes.</summary>
    internal override bool ClosesChunkLater => true;

    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder))]
    internal override async ValueTask CloseChunkAsync(
        int firstBlock, int blocks, long firstRow, long rows, CancellationToken cancellationToken)
    {
        if (Abandoned is not null)
        {
            return;
        }

        if (_hashed && _tap is { } tap)
        {
            await tap.ChunkClosedAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_hashed)
        {
            // A chunk's full pages go to the scratch; what the end needs of the chunks is where the first and the last lie.
            RunScratch hashScratch = Scratch ?? throw new InvalidOperationException("A locating builder needs the writer's scratch.");
            await Buckets.SpillAsync(hashScratch, cancellationToken).ConfigureAwait(false);
            _firstChunkBlock = _chunks++ == 0 ? firstBlock : _firstChunkBlock;
            _lastChunkBlock = firstBlock;
            _lastChunkBlocks = blocks;
            return;
        }

        long end = _rows ? firstRow + rows : (long)firstBlock + blocks;
        ChunkKeys chunk = _spare;
        _table.Cut(end, chunk);

        // The carried keys are interned again under new ids: the trigrams met lately name the old ones.
        _recentTrigrams.Clear();
        try
        {
            RunScratch scratch = Scratch ?? throw new InvalidOperationException("A locating builder needs the writer's scratch.");
            _chunkRuns.Add(_rows
                ? await SortedRawAsync(scratch, chunk, firstBlock, blocks, cancellationToken).ConfigureAwait(false)
                : await PostingsRawAsync(scratch, chunk, firstBlock, blocks, cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            _table.Reclaim(chunk);
        }

        if (!_rows)
        {
            // The carried suffix was re-interned: its ids are new, and so are their last blocks.
            _lastBlock.AsSpan().Fill(-1);
            foreach ((int key, long position) in _table.Log)
            {
                if ((uint)key >= (uint)_lastBlock.Length)
                {
                    GrowLastBlocks(key);
                }

                _lastBlock[key] = (int)position;
            }
        }
    }

    /// <summary>
    /// Merges the chunk runs -- after the runs an append absorbed -- into the entry's run, and the
    /// last chunk's into a run of its own when an append would re-open it.
    /// </summary>
    internal override async ValueTask EndOfDataAsync(CancellationToken cancellationToken)
    {
        if (_hashed)
        {
            await EndHashedAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (Abandoned is not null || (_chunkRuns.Count == 0 && Absorbed is not { Count: > 0 }))
        {
            return;
        }

        RunScratch scratch = Scratch ?? throw new InvalidOperationException("A locating builder needs the writer's scratch.");
        RawRun? tail = null;
        List<RawRun> mains = [.. _chunkRuns];
        if (BlockRows > 0 && _row % BlockRows != 0 && mains.Count > 0)
        {
            tail = mains[^1];
            mains.RemoveAt(mains.Count - 1);
        }

        if (mains.Count > 0 || Absorbed is { Count: > 0 })
        {
            Emit(await MergeMainsAsync(scratch, mains, cancellationToken).ConfigureAwait(false));
        }

        if (tail is not null)
        {
            Emit(await FinalAsync([Open(scratch, tail, 0)], tail.FirstBlock, tail.BlockCount, cancellationToken).ConfigureAwait(false));
            tail.Release(scratch);
        }

        _chunkRuns.Clear();
        Absorbed = null;
    }

    /// <summary>
    /// The hashed postings' runs, from the buckets, a bucket sorted at a time in the hashes' order: the run of every chunk but
    /// the last, and the last's of its own when the data ends inside a block, which an append re-opens, as the merge of the
    /// chunks' runs cuts them. A hash's blocks go to the run whose chunks hold them. Places in units of several blocks make
    /// one run over the units, which no append re-opens (hashed runs are never absorbed).
    /// </summary>
    private async ValueTask EndHashedAsync(CancellationToken cancellationToken)
    {
        if (Abandoned is not null || _chunks == 0 || _buckets is not { } buckets)
        {
            return;
        }

        RunScratch scratch = Scratch ?? throw new InvalidOperationException("A locating builder needs the writer's scratch.");
        await buckets.SpillAsync(scratch, cancellationToken).ConfigureAwait(false);
        await buckets.RefineAsync(scratch, cancellationToken).ConfigureAwait(false);
        bool tail = _unitBlocks == 1 && BlockRows > 0 && _row % BlockRows != 0;
        long tailPairs = tail ? buckets.Pairs - PairsBefore(_lastChunkBlock) : 0;
        int mainEnd = tail ? _lastChunkBlock : _lastChunkBlock + _lastChunkBlocks;
        int firstUnit = _firstChunkBlock / _unitBlocks;
        int endUnit = (mainEnd + _unitBlocks - 1) / _unitBlocks;
        HashedRunSink? main = !tail || _chunks > 1
            ? new HashedRunSink(_segmentEntries, firstUnit, endUnit - firstUnit, buckets.Pairs - tailPairs)
            : null;
        HashedRunSink? last = tail ? new HashedRunSink(_segmentEntries, _lastChunkBlock, _lastChunkBlocks, tailPairs) : null;
        uint split = tail ? (uint)_lastChunkBlock : uint.MaxValue;
        int mainSent = 0;
        int lastSent = 0;

        // The buckets after the one being fed are read back and sorted meanwhile, a bucket a lane of the session's, and fed
        // in their order. A sealed scratch is read a bucket at a time: its frames are opened by one cipher.
        int ahead = Lanes is { } lanes && !scratch.SealsFile ? Math.Clamp(lanes.Lanes, 1, BucketsAhead) : 1;
        BucketBuffers[] buffers = new BucketBuffers[ahead];
        Task<int>?[] sorting = new Task<int>?[ahead];
        int largest = buckets.Largest;
        try
        {
            for (int slot = 0; slot < ahead && slot < buckets.Buckets; slot++)
            {
                // Made once for the largest bucket, so that no bucket's sort grows them.
                buffers[slot] = new BucketBuffers();
                buffers[slot].Reserve(largest);
                sorting[slot] = SortAheadAsync(buckets, slot, scratch, buffers[slot], ahead > 1, cancellationToken);
            }

            for (int bucket = 0; bucket < buckets.Buckets; bucket++)
            {
                int slot = bucket % ahead;
                int count = await sorting[slot]!.ConfigureAwait(false);
                Feed(buffers[slot], count, split, main, last);
                if (bucket + ahead < buckets.Buckets)
                {
                    sorting[slot] = SortAheadAsync(buckets, bucket + ahead, scratch, buffers[slot], ahead > 1, cancellationToken);
                }

                // The segments the bucket closed go out at once, where the writer can take them.
                if (Stream is { } stream)
                {
                    mainSent = Send(main, mainSent);
                    lastSent = Send(last, lastSent);
                    await stream(this, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // The buckets sorted ahead read the scratch the writer lets go once this fails: they end first, and what they
            // threw is this failure's.
            foreach (Task<int>? sort in sorting)
            {
                if (sort is not null)
                {
                    await ((Task)sort).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }

            throw;
        }
        finally
        {
            // Every sort has ended either way: the buffers go back to the pool, for the next file's buckets.
            foreach (BucketBuffers? held in buffers)
            {
                held?.Release();
            }
        }

        if (main is not null)
        {
            Emit(main.Finish(), mainSent);
        }

        if (last is not null)
        {
            Emit(last.Finish(), lastSent);
        }

        buckets.Dispose();
        _buckets = null;
        _chunks = 0;
        _pairsAtBlockClose.Clear();
    }

    /// <summary>
    /// Bucket <paramref name="bucket"/> read back and sorted into <paramref name="buffers"/>, on a lane of the session's of
    /// its own when <paramref name="aside"/> and one is free now, on the caller's thread otherwise: the caller holds a lane
    /// already, a job's or a block's in flight, and a wait for another could wait for the very lane it holds.
    /// </summary>
    private Task<int> SortAheadAsync(
        HashedBuckets buckets, int bucket, RunScratch scratch, BucketBuffers buffers, bool aside, CancellationToken cancellationToken)
    {
        LaneBudget? lanes = Lanes;
        long entered = 0;
        if (!aside || lanes is null || !Execution.Lanes.TryTake(lanes, out entered))
        {
            return buckets.SortedAsync(bucket, scratch, buffers, cancellationToken).AsTask();
        }

        // Started whatever the token says, so that the lane it took is given back by the work and never left behind.
        Func<int, Task>? held = BeforeSort;
        return Execution.Lanes.RunOnAsync(
            lanes,
            entered,
            async () =>
            {
                if (held is not null)
                {
                    await held(bucket).ConfigureAwait(false);
                }

                return await buckets.SortedAsync(bucket, scratch, buffers, cancellationToken).ConfigureAwait(false);
            });
    }

    /// <summary>
    /// A sorted bucket's pairs into the runs, a hash at a time: its blocks before <paramref name="split"/> into
    /// <paramref name="main"/>, the others into <paramref name="last"/>.
    /// </summary>
    private static void Feed(BucketBuffers buffers, int count, uint split, HashedRunSink? main, HashedRunSink? last)
    {
        Span<byte> key = stackalloc byte[sizeof(ulong)];
        ReadOnlySpan<ulong> hashes = buffers.Hashes;
        ReadOnlySpan<uint> blocks = buffers.Blocks;
        for (int at = 0; at < count;)
        {
            ulong hash = hashes[at];
            int end = at + 1;
            while (end < count && hashes[end] == hash)
            {
                end++;
            }

            // The blocks of a hash come in their order: those of the main run first.
            int cut = at;
            while (cut < end && blocks[cut] < split)
            {
                cut++;
            }

            BucketBuffers.Key(hash, key);
            if (cut > at)
            {
                main!.BeginKey(key);
                main.AddBlocks(blocks.Slice(at, cut - at));
                main.EndKey();
            }

            if (end > cut)
            {
                last!.BeginKey(key);
                last.AddBlocks(blocks.Slice(cut, end - cut));
                last.EndKey();
            }

            at = end;
        }
    }

    /// <summary>The pairs noted before block <paramref name="block"/>, at or past the first block of the write.</summary>
    private long PairsBefore(int block)
    {
        int closed = block - _baseBlock;
        return closed <= 0 ? 0 : _pairsAtBlockClose[Math.Min(closed, _pairsAtBlockClose.Count) - 1];
    }

    private void Emit(KeyRun run, int sent = 0)
    {
        Runs.Add(run);
        for (int i = sent; i < run.Payloads.Count; i++)
        {
            Enqueue(run.Payloads[i]);
        }
    }

    /// <summary>Queues the payloads <paramref name="sink"/> cut past the first <paramref name="sent"/>, and says how many it has cut.</summary>
    private int Send(HashedRunSink? sink, int sent)
    {
        if (sink is null)
        {
            return sent;
        }

        IReadOnlyList<PendingPayload> cut = sink.CutPayloads;
        for (int i = sent; i < cut.Count; i++)
        {
            Enqueue(cut[i]);
        }

        return cut.Count;
    }

    /// <summary>
    /// The absorbed runs and the chunk runs, merged in passes of at most
    /// <see cref="RunMerger.MaxFanIn"/> runs, then once into payloads.
    /// </summary>
    private async ValueTask<KeyRun> MergeMainsAsync(RunScratch scratch, List<RawRun> mains, CancellationToken cancellationToken)
    {
        List<RawRun> absorbed = Absorbed ?? [];
        int firstBlock = int.MaxValue;
        int endBlock = 0;
        foreach (RawRun run in (IEnumerable<RawRun>)[.. absorbed, .. mains])
        {
            firstBlock = Math.Min(firstBlock, run.FirstBlock);
            endBlock = Math.Max(endBlock, run.FirstBlock + run.BlockCount);
        }

        List<RawRun> level = mains;
        while (absorbed.Count + level.Count > RunMerger.MaxFanIn)
        {
            // A pass never mixes absorbed runs into a laid one: they are few and first in block
            // order, so the chunk runs alone are narrowed until they fit beside them.
            List<RawRun> next = [];
            for (int from = 0; from < level.Count; from += RunMerger.MaxFanIn)
            {
                List<RawRun> group = level.GetRange(from, Math.Min(RunMerger.MaxFanIn, level.Count - from));
                if (group.Count == 1)
                {
                    next.Add(group[0]);
                    continue;
                }

                RawRun first = group[0];
                RawRun last = group[^1];
                using RawRunWriter writer = new RawRunWriter(
                    scratch, _rows, _layout.Width, first.FirstBlock, last.FirstBlock + last.BlockCount - first.FirstBlock);
                List<RunCursor> cursors = [];
                for (int i = 0; i < group.Count; i++)
                {
                    cursors.Add(Open(scratch, group[i], i));
                }

                await RunMerger.MergeAsync(cursors, _layout, _rows, writer, cancellationToken).ConfigureAwait(false);
                next.Add(await writer.FinishAsync(cancellationToken).ConfigureAwait(false));
                foreach (RawRun input in group)
                {
                    input.Release(scratch);
                }
            }

            level = next;
        }

        List<RunCursor> all = [];
        foreach (RawRun run in absorbed)
        {
            all.Add(Open(AbsorbedScratch!, run, all.Count));
        }

        foreach (RawRun run in level)
        {
            all.Add(Open(scratch, run, all.Count));
        }

        KeyRun merged = await FinalAsync(all, firstBlock, endBlock - firstBlock, cancellationToken).ConfigureAwait(false);
        foreach (RawRun run in level)
        {
            run.Release(scratch);
        }

        return merged;
    }

    private RunCursor Open(RunScratch scratch, RawRun run, int ordinal) =>
        new RunCursor(
            run.Held ? new HeldWindowSource(run) : new RawWindowSource(scratch, run), _layout, _rows, ordinal);

    /// <summary>The cursors merged once into the run's payloads.</summary>
    private async ValueTask<KeyRun> FinalAsync(
        List<RunCursor> cursors, int firstBlock, int blockCount, CancellationToken cancellationToken)
    {
        PayloadRunSink sink = new PayloadRunSink(
            _layout, _utf8, _rows, _segmentEntries, firstBlock, blockCount, BlockRows, WideRowsAbove);
        await RunMerger.MergeAsync(cursors, _layout, _rows, sink, cancellationToken).ConfigureAwait(false);
        return sink.Finish();
    }

    // Every array here is rented, and goes back once the chunk's run is laid in the scratch.
    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<RawRun> PostingsRawAsync(
        RunScratch scratch, ChunkKeys chunk, int firstBlock, int blocks, CancellationToken cancellationToken)
    {
        (int distinct, Block<int> ranked, Block<int> starts, Block<uint> lists) = SortPostings(chunk);
        int entries = chunk.Log.Count;
        int keyBytes = KeyBytesOf(chunk, ranked, distinct);
        long held = RawRun.HeldBytes(distinct, keyBytes, hasRows: false, entries);
        RawRun run;
        if (await scratch.AdmitAsync(held, cancellationToken).ConfigureAwait(false))
        {
            // Held: the blocks are the run, and the merge reads them in place.
            (Block<byte> keys, Block<int> offsets) = Gather(chunk, ranked, distinct, keyBytes);
            run = new RawRun
            {
                HasRows = false,
                KeyWidth = _layout.Width,
                FirstBlock = firstBlock,
                BlockCount = blocks,
                Entries = distinct,
                HeldKeys = keys,
                HeldKeyOffsets = offsets,
                HeldBlockOffsets = starts,
                HeldBlocks = lists,
                Admitted = held,
            };
            Blocks.Return(ranked);
            return run;
        }

        using (RawRunWriter writer = new RawRunWriter(scratch, hasRows: false, _layout.Width, firstBlock, blocks))
        {
            for (int i = 0; i < distinct;)
            {
                i = LayPostings(writer, chunk, ranked, starts, lists, i, distinct);
                if (writer.Full)
                {
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            run = await writer.FinishAsync(cancellationToken).ConfigureAwait(false);
        }

        Blocks.Return(lists);
        Blocks.Return(starts);
        Blocks.Return(ranked);
        return run;
    }

    /// <summary>
    /// The chunk's distinct keys in key order, and each one's block list: <c>Starts</c> says where
    /// each list starts in <c>Lists</c>, and one past the last. The blocks are rented.
    /// </summary>
    private (int Distinct, Block<int> Ranked, Block<int> Starts, Block<uint> Lists) SortPostings(ChunkKeys chunk)
    {
        int distinct = chunk.Ranked(_layout, out Block<int> ranked);
        Block<int> rank = RankOf(ranked, distinct, chunk);
        int entries = chunk.Log.Count;

        // Filling in log order is what makes each block list come out sorted.
        Block<int> starts = Counts(chunk, rank, distinct);
        Block<uint> lists = Blocks.Rent<uint>(Math.Max(entries, 1));
        Block<int> cursorBlock = Blocks.Rent<int>(distinct + 1);
        Span<int> cursor = cursorBlock;
        Span<uint> listed = lists;
        ReadOnlySpan<int> ranks = rank;
        starts.AsSpan(0, distinct + 1).CopyTo(cursor);
        foreach ((int key, long block) in chunk.Log)
        {
            listed[cursor[ranks[key]]++] = checked((uint)block);
        }

        Blocks.Return(cursorBlock);
        Blocks.Return(rank);
        return (distinct, ranked, starts, lists);
    }

    /// <summary>Lays keys from <paramref name="from"/> on, until the window is full or they end; returns where it stopped.</summary>
    private static int LayPostings(
        RawRunWriter writer, ChunkKeys chunk, Block<int> ranked, Block<int> starts, Block<uint> lists, int from, int distinct)
    {
        for (int i = from; i < distinct; i++)
        {
            writer.BeginKey(chunk.KeyBytes(ranked[i]));
            writer.AddBlocks(lists.AsSpan(starts[i], starts[i + 1] - starts[i]));
            if (writer.EndKey())
            {
                return i + 1;
            }
        }

        return distinct;
    }

    private int KeyBytesOf(ChunkKeys chunk, Block<int> ids, int count)
    {
        if (_layout.Shape != KeyShape.Bytes)
        {
            return checked(count * _layout.Width);
        }

        long total = 0;
        for (int i = 0; i < count; i++)
        {
            total += chunk.KeyBytes(ids[i]).Length;
        }

        return checked((int)total);
    }

    /// <summary>The keys <paramref name="ids"/> names, end to end, and for byte keys their offsets; rented.</summary>
    private (Block<byte> Keys, Block<int> Offsets) Gather(ChunkKeys chunk, Block<int> ids, int count, int keyBytes)
    {
        Block<byte> keys = Blocks.Rent<byte>(Math.Max(keyBytes, 1));
        bool offsetted = _layout.Shape == KeyShape.Bytes;
        Block<int> offsets = offsetted ? Blocks.Rent<int>(count + 1) : default;
        int at = 0;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> key = chunk.KeyBytes(ids[i]);
            if (offsetted)
            {
                offsets[i] = at;
            }

            key.CopyTo(keys.AsSpan(at));
            at += key.Length;
        }

        if (offsetted)
        {
            offsets[count] = at;
        }

        return (keys, offsets);
    }

    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<RawRun> SortedRawAsync(
        RunScratch scratch, ChunkKeys chunk, int firstBlock, int blocks, CancellationToken cancellationToken)
    {
        (Block<int> entryIds, Block<long> rows) = SortRows(chunk);
        int entries = chunk.Log.Count;
        int keyBytes = KeyBytesOf(chunk, entryIds, entries);
        long held = RawRun.HeldBytes(entries, keyBytes, hasRows: true, 0);
        RawRun run;
        if (await scratch.AdmitAsync(held, cancellationToken).ConfigureAwait(false))
        {
            (Block<byte> keys, Block<int> offsets) = Gather(chunk, entryIds, entries, keyBytes);
            run = new RawRun
            {
                HasRows = true,
                KeyWidth = _layout.Width,
                FirstBlock = firstBlock,
                BlockCount = blocks,
                Entries = entries,
                HeldKeys = keys,
                HeldKeyOffsets = offsets,
                HeldRows = rows,
                Admitted = held,
            };
        }
        else
        {
            using RawRunWriter writer = new RawRunWriter(scratch, hasRows: true, _layout.Width, firstBlock, blocks);
            for (int i = 0; i < entries;)
            {
                i = LayRows(writer, chunk, entryIds, rows, i, entries);
                if (writer.Full)
                {
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            run = await writer.FinishAsync(cancellationToken).ConfigureAwait(false);
            Blocks.Return(rows);
        }

        Blocks.Return(entryIds);
        return run;
    }

    /// <summary>The chunk's entries in key order, each as its key's id and its row; both rented.</summary>
    private (Block<int> EntryIds, Block<long> Rows) SortRows(ChunkKeys chunk)
    {
        int distinct = chunk.Ranked(_layout, out Block<int> ranked);
        Block<int> rank = RankOf(ranked, distinct, chunk);
        List<(int Key, long Position)> log = chunk.Log;
        int entries = log.Count;

        // A stable counting sort of the rows by their key's rank.
        Block<int> cursorBlock = Counts(chunk, rank, distinct);
        Block<int> entryIds = Blocks.Rent<int>(Math.Max(entries, 1));
        Block<long> rows = Blocks.Rent<long>(Math.Max(entries, 1));
        Span<int> cursor = cursorBlock;
        Span<int> ids = entryIds;
        Span<long> places = rows;
        ReadOnlySpan<int> ranks = rank;
        foreach ((int key, long row) in log)
        {
            int slot = cursor[ranks[key]]++;
            ids[slot] = key;
            places[slot] = row;
        }

        Blocks.Return(cursorBlock);
        Blocks.Return(rank);
        Blocks.Return(ranked);
        return (entryIds, rows);
    }

    /// <summary>Lays entries from <paramref name="from"/> on, until the window is full or they end; returns where it stopped.</summary>
    private static int LayRows(RawRunWriter writer, ChunkKeys chunk, Block<int> entryIds, Block<long> rows, int from, int entries)
    {
        for (int i = from; i < entries; i++)
        {
            if (writer.Add(chunk.KeyBytes(entryIds[i]), rows[i]))
            {
                return i + 1;
            }
        }

        return entries;
    }

    /// <summary>
    /// Where each rank's entries start: <c>[0]</c> is zero and <c>[distinct]</c> the log's length.
    /// </summary>
    private static Block<int> Counts(ChunkKeys chunk, Block<int> rank, int distinct)
    {
        Block<int> block = Blocks.RentCleared<int>(distinct + 1);
        Span<int> starts = block;
        ReadOnlySpan<int> ranks = rank;
        foreach ((int key, _) in chunk.Log)
        {
            starts[ranks[key] + 1]++;
        }

        for (int i = 0; i < distinct; i++)
        {
            starts[i + 1] += starts[i];
        }

        return block;
    }

    private static Block<int> RankOf(Block<int> ranked, int distinct, ChunkKeys chunk)
    {
        int maxId = 0;
        foreach ((int key, _) in chunk.Log)
        {
            maxId = Math.Max(maxId, key);
        }

        // Only the ids the log uses are read, and every one of them is ranked.
        Block<int> rank = Blocks.Rent<int>(maxId + 1);
        for (int i = 0; i < distinct; i++)
        {
            rank[ranked[i]] = i;
        }

        return rank;
    }

    public override void Dispose()
    {
        _table.Dispose();
        _spare.Dispose();
        _buckets?.Dispose();
        _buckets = null;
        Blocks.Return(_recentTrigrams);
        _recentTrigrams = default;
    }
}
