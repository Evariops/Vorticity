using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Indexes;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Writing;

/// <summary>
/// Builds one column's split-block Bloom filters, block by block, from the row ranges the ingest
/// hands it while the batch's arena is live: each valid row is hashed into the open block's set,
/// which is also its exact distinct count, and nothing is ever re-read.
/// </summary>
/// <remarks>
/// A block's set is folded into the generation's and, when the policy asks for it, into a file-wide
/// one, so every level is sized from an exact union rather than from the sum of its children's
/// counts, which would over-size by their overlap. Filters leave as soon as their generation closes
/// rather than at completion, because holding a column's filters to the end of the file would cost
/// more memory than the writer may spend; where the regions land is invisible to a reader, since no
/// layout references them.
/// </remarks>
internal sealed class BloomBuilder : IndexBuilder
{
    /// <summary>Blocks per generation, which is the tree's fanout and not a free parameter.</summary>
    /// <remarks>
    /// How many blocks a generation covers and how many children a node takes are one number: the
    /// fanout is written into every entry's options and a reader rejects a file whose fanout is not
    /// its own, and generations that do not line up with the nodes give filters that prune nothing.
    /// Moving it is a format version and a code change, not a default to tune.
    /// </remarks>
    internal const int GenerationBlocks = BloomIndexOptions.Fanout;

    /// <summary>The file-level filter's own ceiling, in filter blocks.</summary>
    internal const int FileMaxBlocks = 1 << 20;

    /// <summary>Distinct values the file-level resolution may hold before it gives up.</summary>
    internal const int FileHashCeiling = 1 << 22;

    /// <summary>Rows between two of `Auto`'s checks inside a block.</summary>
    private const int CheckStride = 256;

    /// <summary>Values hashed together before their hashes go to the set: a quarter of <see cref="CheckStride"/>.</summary>
    private const int HashBatch = 64;

    /// <summary>The recent hashes a string column's rows are checked against, a power of two.</summary>
    private const int RecentHashes = 1024;

    /// <summary>
    /// The bits of the table of trigrams a text column's values met lately in the open block, 256 KiB, each held with the
    /// block's mark above its 24 bits, 0 the empty slot.
    /// </summary>
    private const int RecentTrigramBits = 16;

    /// <summary>The recent views a string column's rows are checked against before their bytes are read: 32 sets of two.</summary>
    private const int RecentViews = 64;

    /// <summary>The blocks `Auto` watches for a column that repeats one set.</summary>
    private const int RepeatBlocks = 4;

    private readonly IndexSpec _policy;
    private readonly int _maxBlocks;
    private int _firstDistinct;
    private long _blockRawStart;
    private readonly HashSet64 _block = new HashSet64();
    private HashSet64? _file;

    /// <summary>
    /// The tree, which also holds the open generation's union (<see cref="BloomTreeWriter.Generation"/>);
    /// created by the first block the builder keeps, so that a column `Auto` gives up inside its first
    /// block costs none.
    /// </summary>
    private BloomTreeWriter? _tree;

    private BloomTreeWriter TreeWriter => _tree ??= new BloomTreeWriter(
        _policy.FalsePositivePpm, _maxBlocks, _policy.MinDistinct, filters: _policy.Resolutions >= 2, this);

    private int _generationFirst;
    private long _rawBytes;

    // The trigrams a text column's values met lately, made at the first trigram, and the open block's mark above them.
    private Block<uint> _recentTrigrams;
    private uint _trigramMark = 1u << 24;
    private Block<uint> _generationBlockWords;
    private int _generationBlockWordCount;
    private int _blocks;

    private readonly bool _trigrams;

    /// <param name="policy">A <see cref="IndexPolicyKind.Bloom"/> or <see cref="IndexPolicyKind.NgramBloom"/> policy.</param>
    internal BloomBuilder(IndexSpec policy)
    {
        _policy = policy;
        _maxBlocks = MaxBlocksOf(policy);
        _trigrams = policy.Kind == IndexPolicyKind.NgramBloom;
        _file = policy.Resolutions >= 3 ? new HashSet64() : null;
    }

    /// <summary>A policy's ceiling, within what a reader takes (<see cref="BloomBuilderLimits.MaxFilterBlocks"/>).</summary>
    /// <param name="policy">The policy.</param>
    internal static int MaxBlocksOf(IndexSpec policy) =>
        (int)Math.Min((uint)policy.MaxBlocks, BloomBuilderLimits.MaxFilterBlocks);

    /// <summary>The kind this builder writes.</summary>
    internal string Kind => _trigrams ? IndexKinds.BloomNgram3 : IndexKinds.BloomSbbf;

    /// <remarks>
    /// The open generation's block filters and the node filters waiting for their level to go out.
    /// They are uncompressed, so what they take in memory is what they will take in the file.
    /// </remarks>
    protected override long OpenBytes => ((long)_generationBlockWordCount * sizeof(uint)) + (_tree?.OpenBytes ?? 0);

    /// <summary>
    /// Rows per block, which bounds a block's raw bytes before it closes, so that `Auto` can give up
    /// inside the first block; 0 when blocks are the caller's batches and have no fixed length.
    /// </summary>
    internal int BlockRows { get; init; }

    /// <summary>Why the file-level filter was dropped, when it was asked for and could not be kept.</summary>
    internal string? FileAbandoned { get; private set; }

    // Filter blocks per closed block of the open generation, from its first: 0 where a block got no filter. A generation's
    // alone, which its close reads: a list of the file's blocks grew with every builder of every object, 37 MB of a
    // consolidation of four hours of log records.
    private readonly int[] _generationFilterBlocks = new int[GenerationBlocks];

    /// <summary>Every generation closed, with the region of its leaves, in block order.</summary>
    internal List<BloomRun> Runs { get; } = [];

    /// <summary>The tree, once <see cref="EndOfDataAsync"/> finished it.</summary>
    internal BloomTree? Tree { get; private set; }

    /// <summary>The blocks, since the builder's first, whose filter was built.</summary>
    internal int Leaves { get; private set; }

    /// <summary>The policy this builder serves.</summary>
    internal IndexSpec Policy => _policy;

    /// <summary>Whether the dtype can be indexed at all, and why not.</summary>
    /// <param name="dtype">The column's dtype.</param>
    /// <param name="reason">Why not.</param>
    /// <returns>Whether a filter can be built.</returns>
    internal static bool Supports(DType dtype, out string? reason) => Supports(dtype, trigrams: false, out reason);

    /// <summary>Whether the dtype can be indexed by this kind, and why not.</summary>
    /// <param name="dtype">The column's dtype.</param>
    /// <param name="trigrams">Whether the index holds trigrams, which only text has.</param>
    /// <param name="reason">Why not.</param>
    /// <returns>Whether a filter can be built.</returns>
    internal static bool Supports(DType dtype, bool trigrams, out string? reason)
    {
        while (dtype.Kind == DTypeKind.Extension)
        {
            dtype = dtype.StorageType;
        }

        if (trigrams)
        {
            reason = dtype.Kind is DTypeKind.Utf8 or DTypeKind.Binary
                ? null
                : $"a trigram index needs text, and this column is {dtype.Kind}";
            return reason is null;
        }

        if (dtype.Kind is DTypeKind.List or DTypeKind.FixedSizeList)
        {
            // A list is indexed through its elements, each into the block of the row that holds it.
            if (trigrams)
            {
                reason = $"a trigram index needs text, and this column is {dtype.Kind}";
                return false;
            }

            DType element = dtype.ElementType;
            while (element.Kind == DTypeKind.Extension)
            {
                element = element.StorageType;
            }

            reason = element.Kind switch
            {
                DTypeKind.Primitive or DTypeKind.Decimal or DTypeKind.Utf8 or DTypeKind.Binary => null,
                DTypeKind.Bool => "a two-value domain has nothing a Bloom filter could skip",
                _ => $"a Bloom filter indexes the scalar elements of a list, and this list holds {element.Kind}",
            };
            return reason is null;
        }

        reason = dtype.Kind switch
        {
            DTypeKind.Primitive or DTypeKind.Decimal or DTypeKind.Utf8 or DTypeKind.Binary => null,
            DTypeKind.Bool => "a two-value domain has nothing a Bloom filter could skip",
            _ => $"a Bloom filter does not index a {dtype.Kind} column",
        };
        return reason is null;
    }

    /// <summary>Hashes rows <c>[start, start + count)</c> of the node into the open block.</summary>
    /// <param name="arena">The batch's arena.</param>
    /// <param name="nodeIndex">The column in it.</param>
    /// <param name="start">The first row.</param>
    /// <param name="count">How many rows.</param>
    internal override void Accumulate(CanonicalArena arena, int nodeIndex, int start, int count)
    {
        if (Abandoned is not null || count <= 0)
        {
            return;
        }

        CanonicalNode storage = arena.GetNode(nodeIndex);
        while (storage.Kind == CanonicalKind.Extension)
        {
            storage = arena.GetNode(storage.StorageIndex);
        }

        if (storage.Kind is CanonicalKind.ListView or CanonicalKind.FixedSizeList)
        {
            Lists(arena, nodeIndex, start, count);
            return;
        }

        Values(arena, nodeIndex, start, count, capacity: BlockRows);
    }

    /// <summary>
    /// A list column's rows: each element of a valid row, into the row's block, so the filter
    /// answers "does any element of a row in this block equal v".
    /// </summary>
    /// <remarks>
    /// A null list names nothing, and a null element is not inserted. The ranges of consecutive
    /// rows that lie end to end are hashed as one, which is every row of a list the writer laid
    /// out. `Auto` judges inside the block only where the block's elements have a bound: a
    /// fixed-size list's are its rows times the size; a list view's are unbounded, and its
    /// verdicts wait for the block's close, where the raw bytes are known.
    /// </remarks>
    private void Lists(CanonicalArena arena, int nodeIndex, int start, int count)
    {
        if (_trigrams)
        {
            Abandon("a trigram index needs text, and this column is a list");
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
        int elements = node.ElementsIndex;
        if (node.Kind == CanonicalKind.FixedSizeList)
        {
            int size = checked((int)node.FixedSize);
            int end = start + count;
            for (int row = start; size > 0 && row < end && Abandoned is null;)
            {
                if (!allValid && !(own.IsValid(row) && wrapper.IsValid(row)))
                {
                    row++;
                    continue;
                }

                int run = row + 1;
                while (run < end && (allValid || (own.IsValid(run) && wrapper.IsValid(run))))
                {
                    run++;
                }

                Values(arena, elements, checked(row * size), checked((run - row) * size), capacity: (long)BlockRows * size);
                row = run;
            }

            return;
        }

        ListRanges ranges = new ListRanges(this, arena, elements);
        switch (node.OffsetPType)
        {
            case PType.U8: ranges.OnSizes<byte>(node, own, wrapper, allValid, start, count); return;
            case PType.U16: ranges.OnSizes<ushort>(node, own, wrapper, allValid, start, count); return;
            case PType.U32: ranges.OnSizes<uint>(node, own, wrapper, allValid, start, count); return;
            case PType.U64: ranges.OnSizes<ulong>(node, own, wrapper, allValid, start, count); return;
            case PType.I8: ranges.OnSizes<sbyte>(node, own, wrapper, allValid, start, count); return;
            case PType.I16: ranges.OnSizes<short>(node, own, wrapper, allValid, start, count); return;
            case PType.I32: ranges.OnSizes<int>(node, own, wrapper, allValid, start, count); return;
            default: ranges.OnSizes<long>(node, own, wrapper, allValid, start, count); return;
        }
    }

    /// <summary>A list view's rows, walked with both physical types resolved, as their element ranges.</summary>
    private readonly ref struct ListRanges(BloomBuilder builder, CanonicalArena arena, int elements)
    {
        internal void OnSizes<TOffset>(
            CanonicalNode node, ValidityMask own, ValidityMask wrapper, bool allValid, int start, int count)
            where TOffset : unmanaged
        {
            switch (node.SizePType)
            {
                case PType.U8: Rows<TOffset, byte>(node, own, wrapper, allValid, start, count); return;
                case PType.U16: Rows<TOffset, ushort>(node, own, wrapper, allValid, start, count); return;
                case PType.U32: Rows<TOffset, uint>(node, own, wrapper, allValid, start, count); return;
                case PType.U64: Rows<TOffset, ulong>(node, own, wrapper, allValid, start, count); return;
                case PType.I8: Rows<TOffset, sbyte>(node, own, wrapper, allValid, start, count); return;
                case PType.I16: Rows<TOffset, short>(node, own, wrapper, allValid, start, count); return;
                case PType.I32: Rows<TOffset, int>(node, own, wrapper, allValid, start, count); return;
                default: Rows<TOffset, long>(node, own, wrapper, allValid, start, count); return;
            }
        }

        private void Rows<TOffset, TSize>(
            CanonicalNode node, ValidityMask own, ValidityMask wrapper, bool allValid, int start, int count)
            where TOffset : unmanaged
            where TSize : unmanaged
        {
            ReadOnlySpan<TOffset> offsets = MemoryMarshal.Cast<byte, TOffset>(node.Offsets.Span).Slice(start, count);
            ReadOnlySpan<TSize> sizes = MemoryMarshal.Cast<byte, TSize>(node.Sizes.Span).Slice(start, count);
            long from = 0;
            long to = 0;
            for (int i = 0; i < count; i++)
            {
                long size = ListViewDecoder.Widen(sizes[i]);
                if (size <= 0 || (!allValid && !(own.IsValid(start + i) && wrapper.IsValid(start + i))))
                {
                    continue;
                }

                long offset = ListViewDecoder.Widen(offsets[i]);
                if (offset == to && to > from)
                {
                    to += size;
                    continue;
                }

                Flush(from, to);
                from = offset;
                to = offset + size;
            }

            Flush(from, to);
        }

        private void Flush(long from, long to)
        {
            if (to > from && builder.Abandoned is null)
            {
                builder.Values(arena, elements, checked((int)from), checked((int)(to - from)), capacity: 0);
            }
        }
    }

    /// <summary>Hashes rows <c>[start, start + count)</c> of a node of scalar values into the open block.</summary>
    /// <param name="arena">The batch's arena.</param>
    /// <param name="nodeIndex">The column, or a list's elements.</param>
    /// <param name="start">The first row.</param>
    /// <param name="count">How many rows.</param>
    /// <param name="capacity">
    /// The most values the open block can hold, which bounds its raw bytes for `Auto`'s verdicts
    /// inside the block; 0 when nothing bounds it.
    /// </param>
    private void Values(CanonicalArena arena, int nodeIndex, int start, int count, long capacity)
    {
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
        BloomHash hash = _policy.Hash;
        HashSet64 block = _block;
        if (_trigrams && node.Kind != CanonicalKind.VarBinView)
        {
            Abandon($"a trigram index needs text, and this column is {node.Kind}");
            return;
        }

        switch (node.Kind)
        {
            case CanonicalKind.Primitive:
                Fixed(node.Values.Span, node.PType.ByteWidth(), start, count, allValid, own, wrapper, hash, capacity);
                return;

            case CanonicalKind.Decimal:
                Fixed(node.Values.Span, DecimalStorage.ByteWidth(node.Storage), start, count, allValid, own, wrapper, hash, capacity);
                return;

            case CanonicalKind.Constant:
                _rawBytes += (long)count * node.ConstantElement.Length;
                for (int row = start; row < start + count; row++)
                {
                    if (own.IsValid(row) && wrapper.IsValid(row))
                    {
                        block.Add(SplitBlockBloom.Hash(node.ConstantElement, hash));
                        return;
                    }
                }

                return;

            case CanonicalKind.VarBinView when _trigrams:
            {
                Span<byte> trigram = stackalloc byte[Trigrams.Length];
                Span<ulong> hashes = stackalloc ulong[CheckStride];
                Span<ulong> recent = stackalloc ulong[RecentHashes];
                if (_recentTrigrams.IsEmpty)
                {
                    _recentTrigrams = Blocks.RentCleared<uint>(1 << RecentTrigramBits);
                }

                Span<uint> recentTrigrams = _recentTrigrams;
                uint mark = _trigramMark;
                Span<ulong> seen = stackalloc ulong[2 * RecentViews];
                ReadOnlySpan<byte> views = node.Views.Span;
                ReadOnlySpan<VortexBuffer> buffers = node.DataBuffers;
                int gathered = 0;
                bool fold = _policy.CaseInsensitive;
                _rawBytes += 16L * count;
                for (int row = start; row < start + count; row++)
                {
                    if (allValid || (own.IsValid(row) && wrapper.IsValid(row)))
                    {
                        if (Seen(seen, views, row, ref _rawBytes))
                        {
                            continue;
                        }

                        ReadOnlySpan<byte> value = ValueAt(views, buffers, row);
                        if (hash != BloomHash.XxHash3)
                        {
                            for (int i = 0; i + Trigrams.Length <= value.Length; i++)
                            {
                                Trigrams.Copy(value.Slice(i, Trigrams.Length), fold, trigram);
                                if (Fresh(recent, SplitBlockBloom.Hash(trigram, hash), hashes, ref gathered))
                                {
                                    block.AddRange(hashes);
                                    gathered = 0;
                                }
                            }

                            continue;
                        }

                        // The trigram a window of three bytes rolled over the value, each byte folded once, and checked
                        // against the trigrams the block met lately before it is hashed: a value's words recur, and each
                        // recurring trigram was copied, hashed and only then found met. A trigram met is held with the
                        // block's mark above its 24 bits, so that the next block, marked anew, meets none of them.
                        if (value.Length < Trigrams.Length)
                        {
                            continue;
                        }

                        uint key = ((uint)Trigrams.Folded(value[0], fold) << 8) | ((uint)Trigrams.Folded(value[1], fold) << 16);
                        for (int i = Trigrams.Length - 1; i < value.Length; i++)
                        {
                            key = (key >> 8) | ((uint)Trigrams.Folded(value[i], fold) << 16);
                            ref uint met = ref recentTrigrams[(int)((key * 0x9E37_79B1u) >> (32 - RecentTrigramBits))];
                            if (met == (key | mark))
                            {
                                continue;
                            }

                            met = key | mark;
                            hashes[gathered++] = XxHash3Fixed.Hash3(key);
                            if (gathered == hashes.Length)
                            {
                                block.AddRange(hashes);
                                gathered = 0;
                            }
                        }
                    }
                }

                block.AddRange(hashes[..gathered]);
                return;
            }

            case CanonicalKind.VarBinView:
            {
                Span<ulong> hashes = stackalloc ulong[CheckStride];
                Span<ulong> recent = stackalloc ulong[RecentHashes];
                Span<ulong> seen = stackalloc ulong[2 * RecentViews];
                ReadOnlySpan<byte> views = node.Views.Span;
                ReadOnlySpan<VortexBuffer> buffers = node.DataBuffers;
                int gathered = 0;
                _rawBytes += 16L * count;
                for (int row = start; row < start + count; row++)
                {
                    if (allValid || (own.IsValid(row) && wrapper.IsValid(row)))
                    {
                        if (Seen(seen, views, row, ref _rawBytes))
                        {
                            continue;
                        }

                        if (Fresh(recent, SplitBlockBloom.Hash(ValueAt(views, buffers, row), hash), hashes, ref gathered))
                        {
                            block.AddRange(hashes);
                            gathered = 0;
                        }
                    }
                }

                block.AddRange(hashes[..gathered]);
                return;
            }

            default:
                Abandon($"a Bloom filter does not index a {node.Kind} column");
                return;
        }
    }

    /// <summary>
    /// Fixed-width values. `Auto` checks its share every <see cref="CheckStride"/> rows: the block's
    /// distinct count so far can only grow, and a full block bounds its raw bytes, so a verdict
    /// reached here is the one the block's close would reach, a block's hashing earlier. The block
    /// holds at most <paramref name="capacity"/> values: its rows, or a fixed-size list's rows times
    /// the size; a list view's elements pass 0, and are judged at the block's close.
    /// </summary>
    private void Fixed(
        ReadOnlySpan<byte> values, int width, int start, int count, bool allValid,
        ValidityMask own, ValidityMask wrapper, BloomHash hash, long capacity)
    {
        _rawBytes += (long)count * width;
        HashSet64 block = _block;
        bool checks = capacity > 0 && AutoShare > 0 && BlockRows > 0;
        int end = start + count;
        int row = start;
        bool inline = hash == BloomHash.XxHash3 && width <= 16;
        Span<ulong> hashes = stackalloc ulong[CheckStride];
        while (row < end)
        {
            int stop = Math.Min(end, row + CheckStride);
            if (inline && allValid)
            {
                HashRows(values, width, row, stop, block, hashes);
                row = stop;
            }
            else if (inline)
            {
                // Every row of the stride hashed in a batch, then the valid rows' hashes kept a word of validity at a time: a
                // column with a bitmap hashed each valid row alone, by the general hash.
                Span<ulong> stride = hashes[..(stop - row)];
                XxHash3Fixed.HashRows(values, width, row, stop, stride);
                int kept = 0;
                for (int at = 0; at < stride.Length; at += 64)
                {
                    ulong valid = Word(in own, row + at) & Word(in wrapper, row + at);
                    int words = Math.Min(64, stride.Length - at);
                    for (int j = 0; j < words; j++)
                    {
                        stride[kept] = stride[at + j];
                        kept += (int)((valid >> j) & 1);
                    }
                }

                block.AddRange(stride[..kept]);
                row = stop;
            }

            // The stride's hashes before any probe, as HashRows takes them.
            int gathered = 0;
            for (; row < stop; row++)
            {
                if (allValid || (own.IsValid(row) && wrapper.IsValid(row)))
                {
                    hashes[gathered++] = SplitBlockBloom.Hash(values.Slice(row * width, width), hash);
                }
            }

            block.AddRange(hashes[..gathered]);
            if (checks && GivesUpInBlock(_blockRawStart + (capacity * width)))
            {
                return;
            }
        }
    }

    /// <summary>Sixty-four rows' validity from <paramref name="row"/> on, a bit each: all set for a mask of no null.</summary>
    private static ulong Word(in ValidityMask mask, int row) =>
        mask.AllValid ? ulong.MaxValue : mask.AllInvalid ? 0 : Arrays.Decoders.Canonical.BitWords.Load(mask.Bits, mask.BitOffset + row);

    /// <summary>
    /// Gathers <paramref name="value"/> unless it is a recent hash, which the set holds already or
    /// will once the gathered ones are added; returns whether the gathered hashes fill their span.
    /// </summary>
    /// <remarks>
    /// A column of few strings hashes the same few values row after row, each of which would pay
    /// the set's mix and probe again. The recent hashes are a direct-mapped table on the stack for
    /// one call, picked by the hash's own low bits: a collision there only costs the probe it would
    /// have saved, so it takes no seed. Zero is the empty slot, and a zero hash always goes on.
    /// </remarks>
    private static bool Fresh(Span<ulong> recent, ulong value, Span<ulong> hashes, ref int gathered)
    {
        ref ulong seen = ref recent[(int)value & (RecentHashes - 1)];
        if (seen == value && value != 0)
        {
            return false;
        }

        seen = value;
        hashes[gathered++] = value;
        return gathered == hashes.Length;
    }

    /// <summary>
    /// Counts the bytes of row <paramref name="row"/>'s value, and returns whether its view is one
    /// this call has seen, after which it remembers it.
    /// </summary>
    /// <remarks>
    /// Two equal views are one value, inline or in a buffer, so a value seen in the call has been
    /// gathered already, with every hash it makes: its bytes need not be read, nor hashed, again.
    /// <see cref="Fresh"/> drops a repeated value only once it is hashed, and a column of few
    /// strings spends most of its time on those hashes and on reaching the bytes. The views seen
    /// are a table on the stack, sets of two picked by a mix of the view, the newer first: two
    /// values that share a set both stay, where one slot a set lost two of a column's five labels
    /// on every row. A miss only costs the hash it would have saved. The empty view is the empty
    /// slot, and always goes on.
    /// </remarks>
    private static bool Seen(Span<ulong> seen, ReadOnlySpan<byte> views, int row, ref long rawBytes)
    {
        ulong low = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetReference(views), row * 16));
        ulong high = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetReference(views), (row * 16) + 8));
        rawBytes += (uint)low;
        int set = 4 * (int)(((low ^ high) * 0x9E37_79B9_7F4A_7C15UL) >> (64 - 5));
        if ((low | high) != 0
            && ((seen[set] == low && seen[set + 1] == high) || (seen[set + 2] == low && seen[set + 3] == high)))
        {
            return true;
        }

        seen[set + 2] = seen[set];
        seen[set + 3] = seen[set + 1];
        seen[set] = low;
        seen[set + 1] = high;
        return false;
    }

    /// <summary>Row <paramref name="row"/>'s value: in its view up to twelve bytes, in its data buffer past that.</summary>
    internal static ReadOnlySpan<byte> ValueAt(ReadOnlySpan<byte> views, ReadOnlySpan<VortexBuffer> buffers, int row)
    {
        ReadOnlySpan<byte> view = views.Slice(row * 16, 16);
        int size = BinaryPrimitives.ReadInt32LittleEndian(view);
        return size <= 12
            ? view.Slice(4, size)
            : buffers[BinaryPrimitives.ReadInt32LittleEndian(view[8..])].Span.Slice(BinaryPrimitives.ReadInt32LittleEndian(view[12..]), size);
    }

    /// <summary>
    /// Rows <c>[start, stop)</c> of an all-valid fixed-width column hashed by XxHash3's own short
    /// path for the width, resolved once for the whole range instead of per row, into
    /// <paramref name="hashes"/>, the caller's scratch of at least that many, then added to the set.
    /// </summary>
    /// <remarks>
    /// Every row is hashed before the set takes any of them, so that a probe whose branch was
    /// guessed wrong waits for no hash: the rows' hashes do not depend on one another, and a loop
    /// that only computes them overlaps them all. Four- and eight-byte values are hashed
    /// <see cref="HashBatch"/> at a time where <see cref="XxHash3Fixed.IsVectorized"/>, eight an
    /// instruction.
    /// </remarks>
    internal static void HashRows(
        ReadOnlySpan<byte> values, int width, int start, int stop, HashSet64 block, Span<ulong> hashes)
    {
        hashes = hashes[..(stop - start)];
        XxHash3Fixed.HashRows(values, width, start, stop, hashes);

        block.AddRange(hashes);
    }

    /// <summary>
    /// `Auto`'s check inside a block: the filter the distinct values seen so far need, against a
    /// bound on the block's raw bytes at its close.
    /// </summary>
    /// <param name="rawBound">The column's raw bytes once the block is full.</param>
    /// <returns>Whether the builder gave up.</returns>
    private bool GivesUpInBlock(long rawBound)
    {
        int distinct = _block.Count;
        if (distinct == 0 || distinct < _policy.MinDistinct || Committed)
        {
            return false;
        }

        long projected = Bytes + ((long)SplitBlockBloom.BlocksFor(
            distinct, _policy.FalsePositivePpm, _maxBlocks) * SplitBlockBloom.WordsPerBlock * sizeof(uint));
        if (projected * 1000 <= rawBound * AutoShare)
        {
            return false;
        }

        GiveUp(projected, rawBound);
        return true;
    }

    private void GiveUp(long projected, long raw) =>
        Abandon(
            $"Auto gave it up: {projected} bytes of filters against {raw} raw bytes of column, " +
            $"over its share of {AutoShare}‰. An explicit Bloom policy overrides the share");

    /// <summary>
    /// Seals the open block: sizes and fills its filter, folds its values into the coarser sets,
    /// and closes the generation on its k-th block.
    /// </summary>
    internal override void CloseBlock()
    {
        int block = _blocks++;
        _blockRawStart = _rawBytes;

        // The next block's trigrams are met afresh: a mark of their own, the table emptied once the 255 marks are spent.
        _trigramMark += 1u << 24;
        if (_trigramMark == 0)
        {
            _recentTrigrams.Clear();
            _trigramMark = 1u << 24;
        }
        if (Abandoned is not null)
        {
            NoteFilterBlocks(block, 0);
            return;
        }

        int distinct = _block.Count;
        int filterBlocks = 0;
        if (distinct > 0 && distinct >= _policy.MinDistinct)
        {
            // A leaf is clamped to the ceiling rather than dropped, so its bits stay those of the
            // reference implementation.
            filterBlocks = SplitBlockBloom.BlocksFor(distinct, _policy.FalsePositivePpm, _maxBlocks);
            int words = filterBlocks * SplitBlockBloom.WordsPerBlock;

            // `Auto` gives up before building when the filters would already outweigh their share
            // of the column's raw bytes: the column compresses to no more than those, so the
            // verdict the chunk would reach is already known and the filter is never laid out.
            long projected = Bytes + ((long)words * sizeof(uint));
            if (AutoShare > 0 && !Committed && projected * 1000 > _rawBytes * AutoShare)
            {
                GiveUp(projected, _rawBytes);
                NoteFilterBlocks(block, 0);
                return;
            }

            EnsureWords(ref _generationBlockWords, _generationBlockWordCount + words);
            Span<uint> filter = _generationBlockWords.AsSpan(_generationBlockWordCount, words);
            filter.Clear();
            _block.InsertInto(filter);
            _generationBlockWordCount += words;
        }

        NoteFilterBlocks(block, filterBlocks);
        Leaves += filterBlocks > 0 ? 1 : 0;
        if (_policy.Resolutions >= 2)
        {
            if (TreeWriter.Generation is { } generation)
            {
                generation.AddAll(_block);
                if (generation.Count > TreeWriter.Capacity && PassesTheCeiling())
                {
                    return;
                }
            }

            if (AutoShare > 0 && block < RepeatBlocks && GivesUpOnRepeats(block, distinct))
            {
                return;
            }
        }

        if (_file is not null)
        {
            _file.AddAll(_block);
            if (_file.Count > FileHashCeiling)
            {
                FileAbandoned = $"the file holds more than {FileHashCeiling} distinct values";
                _file.Dispose();
                _file = null;
            }
        }

        _block.Clear();
        if (block + 1 - _generationFirst == GenerationBlocks)
        {
            CloseGeneration();
        }
    }

    /// <summary>Notes the filter blocks of <paramref name="block"/>, a block of the open generation; nothing past it, the builder given up.</summary>
    private void NoteFilterBlocks(int block, int filterBlocks)
    {
        if ((uint)(block - _generationFirst) < GenerationBlocks)
        {
            _generationFilterBlocks[block - _generationFirst] = filterBlocks;
        }
    }

    /// <summary>
    /// The open generation holds more values than a node of the ceiling: its node gets no filter.
    /// `Auto` gives the column up when that is its first generation, because a probe would then
    /// have to read every block's filter, and a sorted run serves such a column instead.
    /// </summary>
    /// <returns>Whether the builder gave up.</returns>
    private bool PassesTheCeiling()
    {
        TreeWriter.PassGeneration();
        if (AutoShare <= 0 || _generationFirst != _start)
        {
            return false;
        }

        Abandon(
            $"Auto gave it up: its first generation holds more than {TreeWriter.Capacity} distinct values, " +
            $"more than a filter of {_maxBlocks} blocks holds at {_policy.FalsePositivePpm} ppm, so a " +
            "probe would read every block's filter; a sorted-runs index serves such a column");
        return true;
    }

    /// <summary>
    /// `Auto`'s verdict on a column whose first blocks hold one and the same set: a block filter
    /// then says "maybe" for every value the generation holds, and prunes nothing.
    /// </summary>
    /// <remarks>
    /// The sets are equal exactly when, after each block's fold, the union is as large as the block
    /// and as the first block: no block lacked a value another had. A column cycling through a
    /// handful of values over a whole file is the case this catches.
    /// <para>
    /// The verdict is deliberately pessimistic, and it is not the whole truth: the leaves of such a
    /// column prune nothing, but the root of its tree still prunes the whole file for a value that
    /// is absent everywhere. What that root costs is not its bytes but the pass that fills it, one
    /// hash and one set insert per row, which is invisible on a wide table and doubles the write of
    /// a column the chooser already encodes for almost nothing. A writer cannot tell those two
    /// apart without timing itself, which would make the bytes it produces depend on the machine,
    /// so it declines here and an explicit <see cref="IndexSpec"/> Bloom buys the root back.
    /// </para>
    /// </remarks>
    /// <param name="block">The block just sealed.</param>
    /// <param name="distinct">Its distinct count.</param>
    /// <returns>Whether the builder gave up.</returns>
    private bool GivesUpOnRepeats(int block, int distinct)
    {
        if (block == 0)
        {
            _firstDistinct = distinct;
        }

        if (distinct == 0 || distinct != _firstDistinct || (_tree?.GenerationCount ?? 0) != distinct)
        {
            _firstDistinct = -1;
            return false;
        }

        if (block + 1 < RepeatBlocks)
        {
            return false;
        }

        Abandon(
            $"Auto gave it up: its first {RepeatBlocks} blocks hold the same {distinct} values, so its " +
            "block filters prune nothing and the pass that would fill their root costs more than a " +
            "default write may spend; an explicit Bloom policy buys it");
        _block.Clear();
        return true;
    }

    /// <summary>The first block this builder saw: 0, or an append's boundary.</summary>
    private int _start;

    internal override void Start(int block, long row)
    {
        _start = block;
        _blocks = block;
        _generationFirst = block;
    }

    /// <summary>
    /// Closes a partial generation at the end of the data, then the tree, whose root takes the
    /// file-level filter when the policy asks for one; all of it in memory, so it completes at once.
    /// </summary>
    internal override ValueTask EndOfDataAsync(CancellationToken cancellationToken)
    {
        if (_blocks > _generationFirst)
        {
            CloseGeneration();
        }

        HashSet64? file = _file;
        _file = null;
        using (file)
        {
            if (Abandoned is not null)
            {
                _tree?.Abandon();
            }
            else
            {
                // Over the blocks it hashed: after an append, those since the boundary.
                Tree = _tree?.Finish(_start, file is null ? null : () => FileFilter(file));
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>The file-wide filter under the file-level ceiling, or null with the reason kept.</summary>
    private uint[]? FileFilter(HashSet64 file)
    {
        int distinct = file.Count;
        if (distinct == 0 || distinct < _policy.MinDistinct)
        {
            FileAbandoned = $"the file holds {distinct} distinct values, under the policy's floor of {_policy.MinDistinct}";
            return null;
        }

        int blocks = SplitBlockBloom.BlocksFor(distinct, _policy.FalsePositivePpm, FileMaxBlocks);
        uint[] words = new uint[blocks * SplitBlockBloom.WordsPerBlock];
        file.InsertInto(words);
        return words;
    }

    private void CloseGeneration()
    {
        int first = _generationFirst;
        int count = _blocks - first;
        int union = _tree?.GenerationCount ?? 0;
        if (Abandoned is null && _policy.Resolutions >= 2 && AutoShare > 0 && first == 0
            && count == GenerationBlocks && !(_tree?.GenerationPassed ?? false) && union < _policy.MinDistinct)
        {
            // A full first generation under the floor is a dictionary's column: no block and no
            // generation of it got a filter, the dictionary probe answers its equalities, and
            // hashing the rest of the file would buy nothing.
            Abandon(
                $"Auto gave it up: the first {count} blocks hold {union} distinct values, " +
                $"under the floor of {_policy.MinDistinct} the policy asks before a filter pays");
        }

        if (Abandoned is null)
        {
            // Left uncompressed: a filter is uniform bits by construction, so pricing the column's
            // candidates over it is work whose answer is known. The leaves go out before the node
            // that names them.
            PendingPayload? leaves = _generationBlockWordCount > 0
                ? PendingPayload.U32(_generationBlockWords.AsSpan(0, _generationBlockWordCount).ToArray(), compress: false)
                : null;
            if (leaves is not null)
            {
                Enqueue(leaves);
            }

            Runs.Add(new BloomRun(first, count, leaves));
            int[] leafWords = new int[count];
            for (int i = 0; i < count; i++)
            {
                leafWords[i] = _generationFilterBlocks[i] * SplitBlockBloom.WordsPerBlock;
            }

            Array.Clear(_generationFilterBlocks);

            // The tree takes the generation's union with the node, and starts the next one.
            TreeWriter.CloseGeneration(leafWords, leaves);
        }

        _generationFirst = _blocks;
        _generationBlockWordCount = 0;
    }

    /// <remarks>
    /// A Bloom filter on a sorted column is wasted: the zone map already prunes every equality,
    /// block by block, from bounds it holds anyway. The first block is the evidence, a column whose
    /// first block climbs being taken for sorted, because waiting for the file's statistics would
    /// mean waiting for the end, once every filter had been paid for.
    /// </remarks>
    internal override void FirstBlock(bool? sorted)
    {
        if (AutoShare > 0 && Abandoned is null && sorted == true && !_trigrams)
        {
            Abandon("Auto gave it up: the column is sorted, so its zone map already prunes an equality");
        }
    }

    internal override void Abandon(string reason)
    {
        base.Abandon(reason);
        _block.Clear();
        _generationBlockWordCount = 0;
        _file?.Dispose();
        _file = null;
        _tree?.Abandon();
    }

    private static void EnsureWords(ref Block<uint> words, int needed)
    {
        if (words.Length < needed)
        {
            Blocks.Grow(ref words, Math.Max(needed, words.Length * 2));
        }
    }

    public override void Dispose()
    {
        _block.Dispose();
        _file?.Dispose();
        _file = null;
        _tree?.Dispose();
        Blocks.Return(_generationBlockWords);
        _generationBlockWords = default;
        Blocks.Return(_recentTrigrams);
        _recentTrigrams = default;
    }
}

/// <summary>One generation's leaves.</summary>
/// <param name="FirstBlock">The generation's first block.</param>
/// <param name="BlockCount">Its blocks.</param>
/// <param name="Blocks">The block filters of the generation, concatenated in block order; none when no block has one.</param>
internal sealed record BloomRun(int FirstBlock, int BlockCount, PendingPayload? Blocks);
