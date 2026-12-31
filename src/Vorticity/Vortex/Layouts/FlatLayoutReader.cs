using System;

using Vorticity.Arrays;
using Vorticity.Arrays.Metadata;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.IO;
using Vorticity.Serialization.Schemas;
using Vorticity.Types;

namespace Vorticity.Layouts;

/// <summary>
/// Reads a <c>vortex.flat</c> layout: the terminal layout, exactly one segment holding one
/// serialized array and no children at all. The segment is
/// <c>[padding][buffer 0]..[array flatbuffer][u32 flatbuffer length]</c> and the encoding tree is
/// normally read off its tail; when the metadata carries an inline encoding tree the same tree is
/// read from there instead, over byte-identical segment bytes, and the buffer walk simply never
/// reaches the tail. An inline tree that declares no buffer is the array whole, and its segment is
/// never read (<see cref="LayoutNode.Bufferless"/>).
/// </summary>
internal sealed class FlatLayoutReader : LayoutReader
{
    /// <summary>The shared, stateless instance.</summary>
    public static readonly FlatLayoutReader Instance = new FlatLayoutReader();

    private FlatLayoutReader()
    {
    }

    /// <inheritdoc/>
    public override LayoutEncodingId EncodingId => LayoutEncodingId.Flat;

    /// <inheritdoc/>
    public override ReadOnlySpan<byte> IdUtf8 => "vortex.flat"u8;

    /// <summary>
    /// Counts <paramref name="values"/> materialized on the scan's metrics, when it has any: the
    /// count the decode-count tests hold a scan to, per scan and so without a line every core shares.
    /// </summary>
    private static void Decoded(ScanContext context, long values) => context.Metrics?.AddDecoded(values);

    /// <inheritdoc/>
    public override void RegisterSegments(
        in LayoutNode node, RowRange rows, in FieldMask fields, SegmentRequestSet segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        CheckRange(in node, rows);

        // A flat layout is indivisible: whatever rows are wanted, the whole segment is read and the
        // array decoded, then sliced. Upstream says the same with `is_indivisible() -> true`. An
        // inlined tree that declares no buffer is the array whole, and its segment is not read.
        if (node.Bufferless)
        {
            return;
        }

        // A chunk of a variant read through some shredded keys alone: their ranges, not the segment. One read for keys
        // its shredding does not hold reads its segment as any.
        if (segments.VariantKeys is { } reads)
        {
            SegmentSpec spec = SpecOf(in node, 0);
            if (reads.Find(spec.Offset, spec.Length) is { Residual: false } chunk)
            {
                chunk.Register(segments, rows, spec.Offset);
                return;
            }

            // The keys the filter's own pass reads of a chunk the scan reads whole: their ranges beside the segment.
            if (reads.FilterPass?.Find(spec.Offset, spec.Length) is { Residual: false } keyed)
            {
                keyed.Register(segments, rows, spec.Offset);
            }
        }

        // A chunk the split reads a part of, whose geometry the scan knows: the ranges of the part's granules, not the
        // segment (spec C, 2). The chunk is read whole when the part is all of it or most of its bytes.
        if (segments.Granules is { } granules && granules.TryRegister(SpecOf(in node, 0), node.DType, NodeLength(in node), rows, segments))
        {
            return;
        }

        // How much of the segment the decode touches: the fields a projection keeps of a struct
        // stored whole, and for a take a page or two of each of them per wanted row. The segment is
        // read once for every split of its node, so a take's rows are counted over the node, at
        // the share this split wants. A reader that copies what it reads serves a large segment
        // touched little from a mapping instead.
        DType dtype = node.DType;
        int fieldCount = dtype.Kind == DTypeKind.Struct ? dtype.FieldCount : 0;
        int kept = fieldCount == 0 ? 1 : Math.Max(fields.SelectedCount(fieldCount), 1);
        double share = fieldCount == 0 || fields.IsAll ? 1.0 : (double)kept / fieldCount;
        double wanted = (double)segments.WantedShare;
        long cap = wanted < 1 ? (long)Math.Min(wanted * node.RowCount * kept * BytesTouchedPerRow, long.MaxValue) : long.MaxValue;

        RegisterSegment(in node, 0, segments, share, cap);
    }

    /// <summary>
    /// The bytes a decode is taken to touch for each row a take wants of each field: two pages, one
    /// in the values and one in the validity or the offsets beside them.
    /// </summary>
    private const long BytesTouchedPerRow = 2 * 4096;

    /// <inheritdoc/>
    public override int Execute(in LayoutNode node, RowRange rows, in FieldMask fields, ScanContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        CheckRange(in node, rows);

        // A flat node holds an int's rows, so its selection names them itself: only a chunked node, the one a split past
        // 2^31 reads, re-bases a selection counted from its split.
        if (context.HasSelection && context.SelectionBase != 0)
        {
            throw new InvalidOperationException($"A flat node of {NodeLength(in node)} rows was given a selection counted from row {context.SelectionBase}.");
        }

        int total = NodeLength(in node);
        int length = BatchLength(rows);

        // A chunk read by the granules of a part of it: decoded from them alone.
        if (context.Granules is { } granules && !node.Bufferless && granules.Find(SpecOf(in node, 0).Offset, rows) is { } plan)
        {
            return ExecuteGranules(in node, rows, in fields, context, plan, total, length);
        }

        // A chunk of a variant read through some shredded keys alone, each decoded from its range; one read for keys its
        // shredding does not hold, decoded as any chunk, its variant giving its residual alone.
        if (context.VariantKeys is { } reads && !node.Bufferless)
        {
            SegmentSpec spec = SpecOf(in node, 0);
            if (reads.Find(spec.Offset, spec.Length) is { } chunk && chunk.Rows == total)
            {
                if (!chunk.Residual)
                {
                    return ExecuteKeys(in node, rows, in fields, context, chunk, total, length);
                }

                context.Decode.ResidualNext = true;
                try
                {
                    return ExecuteChunk(in node, rows, in fields, context, total, length);
                }
                finally
                {
                    context.Decode.ResidualNext = false;
                }
            }
        }

        // A chunk of a variant column the scan's consumer writes under a shredding of its own: its decode takes the rows as
        // the chunk's shredding holds them and sizes them, not put back together, while the consumer wants them.
        if (context.TakenVariants is { } taken && !node.Bufferless && taken.Find(SpecOf(in node, 0).Offset) is { Wanted: true } take)
        {
            context.TakeNext = take;
            try
            {
                return ExecuteChunk(in node, rows, in fields, context, total, length);
            }
            finally
            {
                context.TakeNext = null;
            }
        }

        return ExecuteChunk(in node, rows, in fields, context, total, length);
    }

    /// <summary>The batch's rows of a chunk read as an array: decoded, retained or sliced, as the batch asks.</summary>
    private int ExecuteChunk(in LayoutNode node, RowRange rows, in FieldMask fields, ScanContext context, int total, int length)
    {
        // The blob is loaded where it is read, not on the way past. Parsing it means copying the
        // array flatbuffer into a node arena, walking the node tree and resolving every buffer spec
        // in the segment; the parse is kept for the next batch that holds the same bytes, and a
        // batch that finds its chunk already decoded and retained never asks for the root at all.
        //
        // The three readers below each load it themselves, immediately before the only use.

        // The selection is in the same space as `rows`, and a flat layout's space is the segment's,
        // so the wanted rows need no translation at all - which is the whole reason the selection
        // is carried in the row argument's coordinate space rather than in absolute file rows.
        if (context.HasSelection)
        {
            return ExecuteSelected(in node, rows, in fields, context, total, length);
        }

        // Dead blocks in this node are handled a level up and not here: this library wraps every
        // column in `vortex.chunked`, even for a single chunk, and a chunked reader clears the mask
        // for its children and says what it means in the selection, so those rows arrive through
        // the selection branch above. A column that is a bare flat node carries no zone map, so its
        // mask never has a dead block either; were that shape to occur, the retained decode below
        // reads it correctly, which is what the chunked form pays for its first batch anyway.

        // A whole-node batch retains nothing, because there is no second batch to serve. This is
        // every file whose chunk is its batch, which is every conformance fixture and every file
        // this library writes at the default edition, so the common path is unchanged.
        if (rows.Start == 0 && length == total)
        {
            ArrayNode wholeRoot = LoadRoot(in node, context);
            if (context.PredicateAtNode && context.PushedKey is null)
            {
                int answered = TryAnswer(in wholeRoot, in node, context, total);
                if (answered >= 0)
                {
                    return answered;
                }
            }

            Decoded(context, total);
            return Narrowed(Decoded(in wholeRoot, in node, in fields, context, total), in fields, context);
        }

        // A chunk larger than a batch is decoded once, not once per batch: decoding `total` and
        // slicing `length` out of it per batch is correct and quadratic, since every batch of the
        // chunk would decode the whole chunk again to deliver its own window of it.
        //
        // The retained node lives in an arena `ResetBatch` does not touch, and the window costs
        // nothing but records: `SliceAcross` appends to the batch's arena records whose buffers are
        // narrowed views onto the retained storage. No bytes move however many rows the window spans,
        // and a VarBinView's data buffers travel as views rather than being rebuilt per batch, which
        // is what the string encodings needed.
        //
        // The batch therefore borrows the retained arena. `ScanContext.Retain` owes the lifetime
        // argument and makes it: an entry touched during the current batch is never evicted.
        long key = ScanContext.SegmentKey(node.Segments[0]);

        // The answer is retained like the chunk is, and for the same reason: a chunk spans several
        // batches, so asking the encoding once per batch would ask it once per batch for one
        // answer. It is kept under a key of its own because the same chunk can be wanted both as an
        // answer and as values, and a cache that confused the two would hand a boolean column to a
        // caller that asked for strings.
        if (context.PredicateAtNode && context.PushedKey is null &&
            TryRetainedAnswer(in node, context, key, total, out CanonicalArena states, out int said))
        {
            return CanonicalSlice.SliceAcross(states, context.Canonical, said, (int)rows.Start, length);
        }

        // A chunk a batch before this one decoded whole is sliced: the one lookup a batch of a chunk
        // whose decode is a set of views pays.
        if (Windowed(context, total) && context.TryPeekRetained(key, out CanonicalArena whole, out int wholeNode))
        {
            return Narrowed(
                CanonicalSlice.SliceAcross(whole, context.Canonical, wholeNode, (int)rows.Start, length), in fields, context);
        }

        // A chunk larger than a window is decoded a window at a time when its encoding can decode a
        // range of its rows, so that what a scan holds decoded at once is a window of each column
        // and not a chunk of each: a chunk of half a million rows is many megabytes a column, and
        // a batch carved out of it reads memory the caches have long given up on, where a window
        // stays in the second-level cache from its decode to its last batch.
        ArrayNode root = default;
        bool loaded = false;
        if (Windowed(context, total) &&
            TryWindow(in node, rows, in fields, context, total, length, ref root, ref loaded, out int windowed))
        {
            return windowed;
        }

        if (!context.TryGetRetained(key, out CanonicalArena held, out int retained))
        {
            Decoded(context, total);

            // Decoded straight into the arena that retains it. Decoding into the batch's arena and
            // deep-copying into one that outlives it would be a second full pass over every byte.
            // `Canonical` is redirected for the duration of this one decode and nothing else
            // changes: the lifetime argument was always about which arena the result lives in, and
            // it lives in the same one.
            ArrayNode chunkRoot = loaded ? root : LoadRoot(in node, context);
            held = context.BeginRetainedDecode();
            retained = -1;
            try
            {
                retained = Decoded(in chunkRoot, in node, in fields, context, total);
            }
            finally
            {
                context.EndRetainedDecode(retained);
            }
        }

        int sliced = CanonicalSlice.SliceAcross(held, context.Canonical, retained, (int)rows.Start, length);
        return Narrowed(sliced, in fields, context);
    }

    /// <summary>
    /// The batch's rows of a chunk read by the granules of a part of it (spec C, 2.3): the ranges read laid at their places in
    /// a region of the chunk's buffers, every other byte of which is left as the arena gives it, which no decoder reads (the
    /// whole suite gave the same answers with them poisoned), the tree loaded over it, and the batch's rows
    /// decoded from it, or its selection, a FastLanes block of 1 024 at a time where the encoding selects. Nothing that would
    /// read the rest of the chunk runs: no answer of the whole node, no retention. The region goes back to the pool once the
    /// rows are decoded, unless they lie in it: kept for the batch, a region of 4 MiB a column of each split came to 72 MiB of
    /// the 86 a question by pod over a day held, for a few kilobytes read into each.
    /// </summary>
    private static int ExecuteGranules(
        in LayoutNode node, RowRange rows, in FieldMask fields, ScanContext context, Indexes.GranulePlans.Plan plan, int total, int length)
    {
        CanonicalArena arena = context.Canonical;
        BlockOwner region = arena.RentApart(checked((int)plan.RegionLength), 1 << plan.Alignment);
        int decoded = -1;
        try
        {
            decoded = DecodedGranules(in node, rows, in fields, context, plan, region, total, length);
            return decoded;
        }
        finally
        {
            arena.Settle(region, [decoded]);
        }
    }

    private static int DecodedGranules(
        in LayoutNode node, RowRange rows, in FieldMask fields, ScanContext context, Indexes.GranulePlans.Plan plan, BlockOwner region, int total,
        int length)
    {
        SegmentSpec spec = SpecOf(in node, 0);
        SegmentRequestSet segments = context.Segments;
        Span<byte> bytes = region.WritableSpan;
        // The holes are not cleared: a part of a large chunk cleared every byte before its ranges, some 34 MB a question of a
        // percentile by service to copy 0.85, a memset of 14.5 % of eight clients' cycles (2026-11-02).
        foreach ((long start, long end) in plan.Ranges.Span)
        {
            int slot = segments.Add(new SegmentSpec(spec.Offset + (ulong)start, checked((uint)(end - start)), 0, 0, 0));
            segments.GetBuffer(slot).Span[..(int)(end - start)].CopyTo(bytes[(int)start..]);
        }

        context.Decode.LoadBlob(plan.Tree.Span, region.Buffer);
        ArrayNode root = context.Nodes.Root;

        // A pushed comparison asked of the encoding over the batch's rows alone: a needle's first pass, which reads a trace's
        // identifiers by their granules to place its spans, decoded eight thousand a granule for a comparison their codes
        // answer, a quarter of the question (2026-11-02).
        if (context.PredicateAtNode && context.PushedKey is null && AnswerRows(context, rows, length, out int asked, out int answering)
            && RangeAnswer(in root, in node, context, total, asked, answering) is int answered and >= 0)
        {
            return answered;
        }

        Decoded(context, length);
        if (context.HasSelection)
        {
            if (context.Decode.SelectsWithoutFullDecode(in root, node.DType))
            {
                return Push(in root, in node, in fields, context, total);
            }

            if (context.TryGetSelectionBounds(out int first, out int last))
            {
                return Narrowed(DecodedSelection(in root, in node, in fields, context, total, first, last + 1 - first), in fields, context);
            }
        }

        return Narrowed(context.Decode.DecodeRootRange(in root, node.DType, total, (int)rows.Start, length, context.KeepEncodings), in fields, context);
    }

    /// <summary>
    /// A chunk of a variant read through some shredded keys alone: each key decoded from its own range
    /// (<see cref="Indexes.VariantKeyReads"/>), the chunk retained under a key of its own when a batch
    /// takes part of it, then the batch's rows sliced or gathered out of it.
    /// </summary>
    private static int ExecuteKeys(
        in LayoutNode node, RowRange rows, in FieldMask fields, ScanContext context, Indexes.VariantKeyReads.Chunk chunk, int total, int length)
    {
        // A predicate on one of the chunk's keys, answered by the key's typed column over the chunk's rows and retained for
        // its batches as a column's answer is (spec E, 4.2); declined, the keys are decoded below and the filter judged on them.
        if (context.PredicateAtNode && context.PushedKey is { } wanted
            && KeyAnswer(in node, rows, context, chunk, wanted, total, length) is int answered and >= 0)
        {
            return answered;
        }
        // The keys read by the granules of the split's rows (spec E, 4.1): decoded from them alone, the selection gathered
        // out of them; nothing retained, which would read the rest of the chunk.
        if (context.Granules is { } granules && chunk.DecodeRange(context, node.DType, node.Segments[0], (int)rows.Start, length, granules) is int ranged and >= 0)
        {
            Decoded(context, length);
            return context.HasSelection ? GatherRebased(context, ranged, (int)rows.Start) : ranged;
        }

        // A part of the chunk: its keys' rows decoded from their whole ranges, where each key's encoding decodes a range, the
        // selection gathered out of them (VariantKeyReads.Chunk.DecodeRange); the chunk's whole decode, retained for its other
        // parts, otherwise.
        if (length < total && chunk.DecodeRange(context, node.DType, node.Segments[0], (int)rows.Start, length, context.Granules, unplanned: true) is int part and >= 0)
        {
            Decoded(context, length);
            return context.HasSelection ? GatherRebased(context, part, (int)rows.Start) : part;
        }

        if (!context.HasSelection && rows.Start == 0 && length == total)
        {
            Decoded(context, total);
            return chunk.Decode(context, node.DType);
        }

        // Under the complement of the segment's key, which no segment's key is: the keys' decode is
        // not the chunk's.
        long key = ~ScanContext.SegmentKey(node.Segments[0]);
        if (!context.TryGetRetained(key, out CanonicalArena held, out int retained))
        {
            Decoded(context, total);
            held = context.BeginRetainedDecode();
            retained = -1;
            try
            {
                retained = chunk.Decode(context, node.DType);
            }
            finally
            {
                context.EndRetainedDecode(retained);
            }
        }

        return context.HasSelection
            ? Gather(held, retained, in fields, context, total)
            : CanonicalSlice.SliceAcross(held, context.Canonical, retained, (int)rows.Start, length);
    }

    /// <summary>
    /// Rows <paramref name="rows"/>, or the selection's, of the answer the pushed predicate on key <paramref name="wanted"/> has over the chunk,
    /// its typed column's encoding asked once for the chunk and the answer retained under a key of its own, as a column's
    /// answer is (<see cref="TryRetainedAnswer"/>); -1 when the chunk declines.
    /// </summary>
    private static int KeyAnswer(
        in LayoutNode node, RowRange rows, ScanContext context, Indexes.VariantKeyReads.Chunk chunk, Compute.PushedVariantKey wanted,
        int total, int length)
    {
        long answerKey = ~ScanContext.SegmentKey(node.Segments[0]) ^ AnswerKey;
        if (!context.TryPeekRetained(answerKey, out CanonicalArena held, out int retained))
        {
            if (!AnswerFits(context, total))
            {
                return -1;
            }

            int words = Compute.PredicateBits.WordsOf(Math.Max(total, 1));
            Block<ulong> rented = Blocks.Rent<ulong>(2 * words);
            try
            {
                Compute.PredicateBits bits = new Compute.PredicateBits(rented.AsSpan(0, words), rented.AsSpan(words, words), total);
                if (!chunk.TryAnswer(context, wanted.Key, wanted.Read, context.PushedPredicate!, context.Granules, rows, ref bits))
                {
                    return -1;
                }

                if (!context.TryGetRetained(answerKey, out held, out retained))
                {
                    held = context.BeginRetainedDecode();
                    retained = -1;
                    try
                    {
                        retained = Answer(context, ref bits);
                    }
                    finally
                    {
                        context.EndRetainedDecode(retained);
                    }
                }
            }
            finally
            {
                Blocks.Return(rented);
            }
        }

        context.PredicateAnswered = true;
        FieldMask all = FieldMask.All;
        return context.HasSelection
            ? Gather(held, retained, in all, context, total)
            : CanonicalSlice.SliceAcross(held, context.Canonical, retained, (int)rows.Start, length);
    }

    /// <summary>
    /// The most rows a window of a chunk holds: sixteen batches of the default size, a megabyte of
    /// fixed-width values or two of string views per column, about what the reference decodes at
    /// once. A window pays the fixed cost of a batch and its encodings' metadata, so a smaller one
    /// makes a cheap encoding pay them more often than the memory it saves is worth: a window in
    /// the first-level cache speeds up a kernel bound by its stores, plain bit-packing, and slows
    /// down nearly every other encoding.
    /// </summary>
    internal const int WindowRows = 1 << 17;

    /// <summary>
    /// Serves the batch out of the window the scan's plan put it in, decoding the window on its
    /// first batch, when the chunk's encoding decodes a range of its rows and materializes them.
    /// </summary>
    /// <param name="node">The flat layout node.</param>
    /// <param name="rows">The batch's rows, in the node's space.</param>
    /// <param name="fields">The projection.</param>
    /// <param name="context">The scan context.</param>
    /// <param name="total">The node's row count.</param>
    /// <param name="length">The batch's row count.</param>
    /// <param name="root">Receives the parsed root when this had to load it, for the caller to reuse.</param>
    /// <param name="loaded">Whether <paramref name="root"/> was loaded.</param>
    /// <param name="result">The batch's node, when served.</param>
    /// <returns><see langword="false"/> when the chunk is to be decoded whole.</returns>
    /// <remarks>
    /// A window is whole batches, as many as fit in <see cref="WindowRows"/>: the plan cuts a span
    /// into batches of one size but the last, and groups them, so no batch straddles two windows
    /// and every batch of a window, the last included, is given the same one. A window is retained
    /// under a key of its own and evicted as a chunk is, once no later batch borrows it; a window
    /// of a single batch is not retained at all, the batch decoding its own rows.
    /// </remarks>
    private bool TryWindow(
        in LayoutNode node, RowRange rows, in FieldMask fields, ScanContext context, int total, int length,
        ref ArrayNode root, ref bool loaded, out int result)
    {
        result = -1;
        if (!WindowOf(in node, context, rows, length, total, out int windowStart, out int windowLength))
        {
            return false;
        }

        int into = (int)(rows.Start - windowStart);
        long? key = windowLength > length ? ScanContext.WindowKey(node.Segments[0], windowStart) : null;
        if (key is long found &&
            context.TryPeekRetained(found, out CanonicalArena hit, out int hitNode) &&
            Holds(hit, hitNode, into + length))
        {
            result = Narrowed(CanonicalSlice.SliceAcross(hit, context.Canonical, hitNode, into, length), in fields, context);
            return true;
        }

        if (!Ranged(in node, context, ref root, ref loaded))
        {
            return false;
        }

        if (key is long claimed &&
            TryAcquireWindow(in root, in node, in fields, context, total, windowStart, windowLength, claimed, out CanonicalArena held, out int window) &&
            Holds(held, window, into + length))
        {
            result = Narrowed(CanonicalSlice.SliceAcross(held, context.Canonical, window, into, length), in fields, context);
            return true;
        }

        // A window of this one batch, or one a window of another shape already holds the key of: the
        // batch's rows are decoded as a range of their own, into the batch, and retained by nothing.
        result = Narrowed(DecodedDirect(in root, in node, in fields, context, total, (int)rows.Start, length), in fields, context);
        return true;
    }

    /// <summary>
    /// Whether the scan grouped the batch in flight into a window smaller than this node, which is
    /// when a window saves anything: a window holding the whole chunk is the chunk decoded whole. A
    /// chunk the scan reads this batch alone of is read as a window of the batch's rows.
    /// </summary>
    private static bool Windowed(ScanContext context, int total) =>
        context.WindowSpan > 0 && (context.WindowSpan < total || context.Share == ChunkShare.Once);

    /// <summary>
    /// The rows from which a batch of a variant is a window of its own. A variant's rows cost what putting each back together
    /// does, however many are decoded at once, and hold several times their columns meanwhile: a window of 131,072 of them held
    /// 110 MB, where its batches hold 25 and take no longer. A shorter batch leaves its window to the ones it is read again with.
    /// </summary>
    private const int VariantWindowRows = 4096;

    /// <summary>
    /// The window of this node the batch in flight belongs to, in the node's row space, when the
    /// scan grouped its batches into windows and the window lies inside the node.
    /// </summary>
    /// <param name="node">The flat layout node.</param>
    /// <param name="context">The scan context, carrying the window the scan's plan gave the batch.</param>
    /// <param name="rows">The batch's rows, in the node's space.</param>
    /// <param name="length">The batch's row count.</param>
    /// <param name="total">The node's row count.</param>
    /// <param name="windowStart">The window's first row, in the node's space.</param>
    /// <param name="windowLength">The window's row count.</param>
    /// <returns><see langword="false"/> when no window was given, or the one given does not fit this node's rows.</returns>
    private static bool WindowOf(
        in LayoutNode node, ScanContext context, RowRange rows, int length, int total, out int windowStart, out int windowLength)
    {
        if (context.Share == ChunkShare.Once || (node.DType.Kind == DTypeKind.Variant && length >= VariantWindowRows))
        {
            windowStart = (int)rows.Start;
            windowLength = length;
            return length > 0;
        }

        windowLength = context.WindowSpan;
        long start = rows.Start - context.WindowLead;
        windowStart = (int)Math.Max(start, 0);
        return windowLength > 0 && start >= 0 && context.WindowLead + (long)length <= windowLength &&
            start + windowLength <= total;
    }

    /// <summary>
    /// Whether the chunk's root decodes a range of its rows and materializes them, parsing the blob
    /// first when no one has: a chunk whose decode is a set of views onto the segment holds nothing
    /// a window would not, and a window of it would parse the blob once per window for no saving.
    /// </summary>
    /// <remarks>Asked of the encodings once per parse of a kept blob, and remembered with it.</remarks>
    private bool Ranged(in LayoutNode node, ScanContext context, ref ArrayNode root, ref bool loaded)
    {
        if (!loaded)
        {
            root = LoadRoot(in node, context);
            loaded = true;
        }

        if (context.BlobRanged is bool known)
        {
            return known;
        }

        bool ranged = context.Decode.DecodesRange(in root) && !context.Decode.MaterializesNothing(in root, node.DType);
        context.BlobRanged = ranged;
        return ranged;
    }

    /// <summary>Whether a retained window holds the rows up to <paramref name="end"/> of it.</summary>
    /// <remarks>
    /// A window's key names where it starts and not how long it is, so this is what makes a window
    /// found under a batch's key the rows the batch wants: every batch of a scan is handed its
    /// window by the one plan, and a reader running a child over rows in another space may land on
    /// a window cut for other rows, which is then left alone rather than sliced past its end.
    /// </remarks>
    private static bool Holds(CanonicalArena arena, int nodeIndex, int end) =>
        arena.GetNode(nodeIndex).Length >= end;

    /// <summary>
    /// The window of the chunk starting at <paramref name="windowStart"/>, retained: found under
    /// <paramref name="key"/>, or decoded now into the arena that retains it.
    /// </summary>
    /// <param name="root">The chunk's parsed root.</param>
    /// <param name="node">The flat layout node.</param>
    /// <param name="fields">The projection.</param>
    /// <param name="context">The scan context.</param>
    /// <param name="total">The node's row count.</param>
    /// <param name="windowStart">The window's first row.</param>
    /// <param name="windowLength">The window's row count.</param>
    /// <param name="key">The window's retention key.</param>
    /// <param name="arena">The arena holding the window.</param>
    /// <param name="nodeIndex">The window's node in <paramref name="arena"/>.</param>
    /// <returns>
    /// Always <see langword="true"/>: a window another context is decoding at that moment is decoded here too, rather
    /// than waited for.
    /// </returns>
    /// <remarks>
    /// The O(n) checks a node's side tables need are remembered from one window to the next under
    /// the node's check scope, and its shared children are retained once for every window of it:
    /// they are facts about the node, and every window of it is the same node.
    /// </remarks>
    private static bool TryAcquireWindow(
        in ArrayNode root, in LayoutNode node, in FieldMask fields, ScanContext context, int total,
        int windowStart, int windowLength, long key, out CanonicalArena arena, out int nodeIndex)
    {
        if (context.TryGetRetained(key, out arena, out nodeIndex))
        {
            return true;
        }

        Decoded(context, windowLength);
        arena = context.BeginRetainedDecode();
        nodeIndex = -1;
        uint? outer = context.Decode.BeginNodeCheckScope(node.Segments[0]);
        try
        {
            nodeIndex = DecodedRange(in root, in node, in fields, context, total, windowStart, windowLength);
        }
        finally
        {
            context.Decode.EndNodeCheckScope(outer);
            context.EndRetainedDecode(nodeIndex);
        }

        return true;
    }

    /// <summary>
    /// Decodes rows <c>[start, start + count)</c> of this node into the batch, retained by nothing,
    /// under the node's check scope so that its checks and shared children serve every batch.
    /// </summary>
    private static int DecodedDirect(
        in ArrayNode root, in LayoutNode node, in FieldMask fields, ScanContext context, int total, int start, int count)
    {
        Decoded(context, count);
        uint? outer = context.Decode.BeginNodeCheckScope(node.Segments[0]);
        try
        {
            return DecodedRange(in root, in node, in fields, context, total, start, count);
        }
        finally
        {
            context.Decode.EndNodeCheckScope(outer);
        }
    }

    /// <summary>
    /// Gathers <see cref="ScanContext.Selection"/> out of the window the scan's plan put the batch
    /// in, found retained or, when <paramref name="mayDecode"/>, decoded now; or, for a selection
    /// too sparse to pay for a window, out of the range it spans, decoded for it alone.
    /// </summary>
    /// <param name="node">The flat layout node.</param>
    /// <param name="rows">The batch's rows, in the node's space; the selection lies inside them.</param>
    /// <param name="fields">The projection.</param>
    /// <param name="context">The scan context, carrying the selection in the node's space.</param>
    /// <param name="total">The node's row count.</param>
    /// <param name="length">The batch's row count.</param>
    /// <param name="mayDecode">Whether anything not yet retained may be decoded, which parses the blob.</param>
    /// <param name="root">Receives the parsed root when this had to load it, for the caller to reuse.</param>
    /// <param name="loaded">Whether <paramref name="root"/> holds the parsed root.</param>
    /// <param name="result">The gathered node, when served.</param>
    /// <returns><see langword="false"/> when the selection is empty, no window was given, or the chunk is not to be read in ranges.</returns>
    /// <remarks>
    /// A selection spanning at least half its batch, a row of it every <see cref="GapOf"/>
    /// rows of its span or closer, is the rows of a pruned or filtered scan, which the next batches
    /// of the window want too, so the window is decoded and kept: its clusters would cover the span
    /// anyway. A sparser one is a take, which wants a few rows of each batch, or of each window
    /// once a take's batch spans the zones between its rows, and the clusters it spans are all it
    /// decodes.
    /// </remarks>
    private bool TryWindowSelected(
        in LayoutNode node, RowRange rows, in FieldMask fields, ScanContext context, int total, int length,
        bool mayDecode, ref ArrayNode root, ref bool loaded, out int result)
    {
        result = -1;
        if (!context.TryGetSelectionBounds(out int from, out int last) ||
            !WindowOf(in node, context, rows, length, total, out int windowStart, out int windowLength))
        {
            return false;
        }

        int end = last - windowStart + 1;
        long? key = windowLength > length ? ScanContext.WindowKey(node.Segments[0], windowStart) : null;
        if (key is long found &&
            context.TryPeekRetained(found, out CanonicalArena hit, out int hitNode) &&
            Holds(hit, hitNode, end))
        {
            result = Narrowed(GatherRebased(context, WholeOf(hit, hitNode, context), windowStart), in fields, context);
            return true;
        }

        if (!mayDecode || !Ranged(in node, context, ref root, ref loaded))
        {
            return false;
        }

        int spanned = last + 1 - from;
        if (key is long claimed && 2L * spanned >= length && (long)GapOf(node.DType) * context.SelectionCount >= spanned &&
            TryAcquireWindow(in root, in node, in fields, context, total, windowStart, windowLength, claimed, out CanonicalArena held, out int window) &&
            Holds(held, window, end))
        {
            result = Narrowed(GatherRebased(context, WholeOf(held, window, context), windowStart), in fields, context);
            return true;
        }

        result = Narrowed(DecodedSelection(in root, in node, in fields, context, total, from, spanned), in fields, context);
        return true;
    }

    /// <summary>
    /// Selected rows further apart than this are decoded as two ranges rather than one: past two
    /// blocks between them, the one range would decode more rows nobody asked for than a second
    /// range costs.
    /// </summary>
    internal const int ClusterGap = 2 * Arrays.Decoders.Compressed.FastLanes.BlockSize;

    /// <summary>
    /// The rows apart at which two selected rows of <paramref name="type"/> are decoded as two ranges: <see cref="ClusterGap"/>,
    /// and for a list of a fixed size the fewest rows whose elements lie that far apart, a row of 768 numbers being as many
    /// values between two rows as 768 rows of a number are. Two at least: neighbours are one range.
    /// </summary>
    internal static int GapOf(DType type) => type.Kind switch
    {
        DTypeKind.Extension => GapOf(type.StorageType),
        DTypeKind.FixedSizeList when type.FixedSize is > 0 and var size =>
            (int)((GapOf(type.ElementType) - 2 + (long)size) / size) + 1,
        _ => ClusterGap,
    };

    /// <summary>
    /// The selection's rows out of the range <c>[from, from + spanned)</c> it spans: that range
    /// decoded, or each cluster of it when rows far apart leave most of it unwanted, a cluster
    /// being rows closer than <see cref="GapOf"/>, its range decoded and gathered, and the
    /// pieces joined in order.
    /// </summary>
    /// <remarks>
    /// A take's batch spans the zones holding its rows, a row or two each, so the range its
    /// selection spans is mostly the rows between them: an encoding that decodes a range and
    /// cannot select would decode all of those, where each cluster costs it a block or so.
    /// </remarks>
    private static int DecodedSelection(
        in ArrayNode root, in LayoutNode node, in FieldMask fields, ScanContext context, int total, int from, int spanned)
    {
        ReadOnlySpan<int> selection = context.Selection;
        int gap = GapOf(node.DType);

        // Rows that far apart or further leave one row fewer of the span unwanted between them:
        // a span with fewer is one cluster, as a band's contiguous rows are, without a walk of its rows,
        // which took a sixth of a narrow filter over ten million rows.
        int clusters = 1;
        if (spanned - selection.Length >= gap - 1)
        {
            for (int i = 1; i < selection.Length; i++)
            {
                clusters += selection[i] - selection[i - 1] >= gap ? 1 : 0;
            }
        }

        if (clusters == 1)
        {
            int decoded = DecodedDirect(in root, in node, in fields, context, total, from, spanned);
            return spanned == context.SelectionCount ? decoded : GatherRebased(context, decoded, from);
        }

        Block<int> parts = Blocks.Rent<int>(clusters);
        Block<int> local = Blocks.Rent<int>(selection.Length);
        uint? outer = context.Decode.BeginNodeCheckScope(node.Segments[0]);
        try
        {
            int part = 0;
            int first = 0;
            for (int i = 1; i <= selection.Length; i++)
            {
                if (i < selection.Length && selection[i] - selection[i - 1] < gap)
                {
                    continue;
                }

                int start = selection[first];
                int count = selection[i - 1] + 1 - start;
                int wanted = i - first;
                Decoded(context, count);
                int decoded = DecodedRange(in root, in node, in fields, context, total, start, count);
                if (wanted == count)
                {
                    parts[part++] = decoded;
                }
                else
                {
                    Span<int> rows = local.AsSpan(0, wanted);
                    for (int k = 0; k < wanted; k++)
                    {
                        rows[k] = selection[first + k] - start;
                    }

                    parts[part++] = Compute.CanonicalFilter.Apply(context.Canonical, decoded, rows);
                }

                first = i;
            }

            return Arrays.Decoders.Canonical.CanonicalConcat.Concat(
                context.Decode, context.Canonical.GetNode(parts[0]).DType, selection.Length, parts);
        }
        finally
        {
            context.Decode.EndNodeCheckScope(outer);
            Blocks.Return(local);
            Blocks.Return(parts);
        }
    }

    /// <summary>
    /// Whether the selection holds at least half the rows between its first and its last, and at
    /// least a block of them: below a block a range decode unpacks a whole block for a few rows,
    /// which the selective route does not.
    /// </summary>
    private static bool Dense(ScanContext context) =>
        context.SelectionCount >= Arrays.Decoders.Compressed.FastLanes.BlockSize &&
        context.TryGetSelectionBounds(out int first, out int last) &&
        2L * context.SelectionCount >= (long)last - first + 1;

    /// <summary>
    /// The selection's rows of <paramref name="nodeIndex"/>, a node of the batch's arena in the
    /// selection's space: a slice, views and no copy, when they are a range, a gather otherwise.
    /// </summary>
    private static int Selected(ScanContext context, int nodeIndex) =>
        context.TryGetSelectionRange(out int first, out int count)
            ? CanonicalSlice.SliceAcross(context.Canonical, context.Canonical, nodeIndex, first, count)
            : Compute.CanonicalFilter.Apply(context.Canonical, nodeIndex, context.Selection);

    /// <summary>The whole of a retained window, as records in the batch's arena viewing the retained storage.</summary>
    private static int WholeOf(CanonicalArena held, int retained, ScanContext context) =>
        CanonicalSlice.SliceAcross(held, context.Canonical, retained, 0, held.GetNode(retained).Length);

    /// <summary>Gathers the selection, in the chunk's space, out of a node whose first row is <paramref name="origin"/>.</summary>
    /// <remarks>
    /// A range is a slice of the node; other indices move by the node's start before the gather: a
    /// batch's selection is a few thousand rows, rebased into a rented buffer.
    /// </remarks>
    private static int GatherRebased(ScanContext context, int nodeIndex, int origin)
    {
        if (context.TryGetSelectionRange(out int first, out int count))
        {
            return CanonicalSlice.SliceAcross(context.Canonical, context.Canonical, nodeIndex, first - origin, count);
        }

        ReadOnlySpan<int> selection = context.Selection;
        Block<int> rented = Blocks.Rent<int>(selection.Length);
        try
        {
            Span<int> rebased = rented;
            for (int i = 0; i < selection.Length; i++)
            {
                rebased[i] = selection[i] - origin;
            }

            return Compute.CanonicalFilter.Apply(context.Canonical, nodeIndex, rebased);
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    /// <summary>Decodes rows <c>[start, start + count)</c> of this node under <paramref name="fields"/>, as <see cref="Decoded(in ArrayNode, in LayoutNode, in FieldMask, ScanContext, int)"/> decodes the whole.</summary>
    private static int DecodedRange(
        in ArrayNode root, in LayoutNode node, in FieldMask fields, ScanContext context, int total, int start, int count)
    {
        if (fields.IsAll)
        {
            return context.Decode.DecodeRootRange(in root, node.DType, total, start, count, context.KeepEncodings);
        }

        FieldMask outer = context.ExchangePushedFields(fields);
        try
        {
            return context.Decode.DecodeRootRange(in root, node.DType, total, start, count, context.KeepEncodings);
        }
        finally
        {
            context.ExchangePushedFields(outer);
        }
    }

    /// <summary>
    /// Produces the selected rows of this node, through the retained chunk when the encoding's
    /// <c>DecodeSelected</c> is the whole-node fallback.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The batch branch above serves one batch at a time and the selection is split across batches
    /// too, so an encoding that lands on <see cref="ArrayDecoder.DecodeSelected"/>'s default would
    /// decode the same node once per batch - in the worst case once per wanted row, decoding the
    /// whole node each time. The cure is the cache the batch path already has, used for the same
    /// reason.
    /// </para>
    /// <para>
    /// It is gated, because for the encodings that override <c>DecodeSelected</c> it would be a
    /// regression rather than a cure: they reach one row without materializing a node at all, and
    /// forcing a full decode on them throws that away.
    /// <see cref="ArrayDecoder.SelectsWithoutFullDecodeOf"/> is the question, asked of the root
    /// node - a specialized root pushes the selection into its own children, and what those
    /// children are is its business, not this reader's.
    /// </para>
    /// <para>
    /// The hit path never parses the blob: the retained entry is looked up before
    /// <see cref="LoadRoot"/>, so only the first batch of a take touches the node arena at all.
    /// </para>
    /// </remarks>
    private int ExecuteSelected(
        in LayoutNode node, RowRange rows, in FieldMask fields, ScanContext context, int total, int length)
    {
        // Nothing to retain when this call is served the whole node, which is the same argument the
        // whole-node batch above makes: no second call will come for the rest of it, so an entry
        // would be created, used once and evicted. It is not free to get this wrong - a take over
        // many small chunks would retain every one of them, and these paths are held to a ceiling
        // in bytes.
        //
        // The predicate is asked here too, because the selective path is where a selective
        // predicate actually lands: a column with a zone map whose blocks the scan can kill reaches
        // this reader with a selection in force, and that is exactly the shape a selective equality
        // makes. Answering only on the branch above would answer only for the columns whose data
        // defeats pruning. The answer is for the whole node and the selection is gathered out of
        // it, which is what `Gather` does for values and for the same reason.
        if (context.PredicateAtNode && context.PushedKey is null)
        {
            long answerKey = ScanContext.SegmentKey(node.Segments[0]);
            if (TryRetainedAnswer(
                    in node, context, answerKey, total, out CanonicalArena answered, out int answer))
            {
                int whole = CanonicalSlice.SliceAcross(answered, context.Canonical, answer, 0, total);
                return Selected(context, whole);
            }
        }

        if (length < total)
        {
            // A look before a claim: whether the chunk is decoded at all is the encoding's to say,
            // and the blob has to be parsed to ask it, so the retained entry is looked for first and
            // claimed only for a decode.
            long key = ScanContext.SegmentKey(node.Segments[0]);
            if (context.TryPeekRetained(key, out CanonicalArena hit, out int hitNode))
            {
                return Gather(hit, hitNode, in fields, context, total);
            }

            // The window the batch falls in, when a batch of this chunk has already decoded it:
            // gathering out of a decoded window beats every route below, the specialized one
            // included, and looking costs a lookup.
            ArrayNode chunkRoot = default;
            bool loaded = false;
            if (Windowed(context, total) &&
                TryWindowSelected(in node, rows, in fields, context, total, length, mayDecode: false, ref chunkRoot, ref loaded, out int gathered))
            {
                return gathered;
            }

            if (!loaded)
            {
                chunkRoot = LoadRoot(in node, context);
            }

            if (!SelectsInScope(in chunkRoot, in node, context))
            {
                // Where the whole chunk would be decoded to gather a few rows out of it, a window of
                // it, or the range the selection spans, is decoded instead when the encoding can.
                if (Windowed(context, total) &&
                    TryWindowSelected(in node, rows, in fields, context, total, length, mayDecode: true, ref chunkRoot, ref loaded, out gathered))
                {
                    return gathered;
                }

                return Gather(Retained(in chunkRoot, in node, context, total, key, out int retained), retained, in fields, context, total);
            }

            // A selection covering most of the rows it spans is a range to the encoding, even one
            // that takes rows without decoding: decoding the span and gathering out of it touches
            // each row once in a kernel's stride, where the selective route pays a positioned read
            // of every row. The rows a partly pruned chunk wants are such a selection, contiguous,
            // and so are the rows a filter keeps of most of its batches. With no window smaller
            // than the chunk, the chunk is the window: decoded once, retained for the batches after
            // this one, as an unselected batch would have it.
            if (Dense(context))
            {
                if (Windowed(context, total))
                {
                    if (TryWindowSelected(in node, rows, in fields, context, total, length, mayDecode: true, ref chunkRoot, ref loaded, out gathered))
                    {
                        return gathered;
                    }
                }
                else
                {
                    return Gather(Retained(in chunkRoot, in node, context, total, key, out int whole), whole, in fields, context, total);
                }
            }

            // The specialized route re-establishes its own invariants once per batch, and this is
            // where that stops. The encoding takes its rows without decoding the node -- that part
            // works -- but the O(n) checks it runs on its side tables are facts about the node, not
            // about the selection, so an encoding like `vortex.runend` or ALP re-walks its whole
            // run-end or patch table on every visit. The scope is opened only here, under
            // `length < total`, because below that the node is visited once and there is nothing to
            // remember.
            uint? outer = context.Decode.BeginNodeCheckScope(node.Segments[0]);
            try
            {
                return Push(in chunkRoot, in node, in fields, context, total);
            }
            finally
            {
                context.Decode.EndNodeCheckScope(outer);
            }
        }

        // A batch over the whole node whose rows are a few clusters of it, which is what a take over
        // the zones of a chunk asks: an encoding that decodes ranges and cannot select decodes the
        // clusters rather than the node.
        ArrayNode wholeRoot = default;
        bool parsed = false;
        if (Ranged(in node, context, ref wholeRoot, ref parsed) &&
            !context.Decode.SelectsWithoutFullDecode(in wholeRoot, node.DType) &&
            Scattered(context, node.DType, total) &&
            context.TryGetSelectionBounds(out int first, out int last))
        {
            return Narrowed(
                DecodedSelection(in wholeRoot, in node, in fields, context, total, first, last + 1 - first), in fields, context);
        }

        if (!parsed)
        {
            wholeRoot = LoadRoot(in node, context);
        }

        return Push(in wholeRoot, in node, in fields, context, total);
    }

    /// <summary>
    /// Whether the chunk's root takes a selection of its rows without decoding the rest, asked under the scope its decode
    /// runs in: a struct answers for a field decoded whole once for every batch only where that scope keeps it.
    /// </summary>
    private static bool SelectsInScope(in ArrayNode root, in LayoutNode node, ScanContext context)
    {
        uint? outer = context.Decode.BeginNodeCheckScope(node.Segments[0]);
        try
        {
            return context.Decode.SelectsWithoutFullDecode(in root, node.DType);
        }
        finally
        {
            context.Decode.EndNodeCheckScope(outer);
        }
    }

    /// <summary>
    /// Whether the selection's clusters, decoded range by range, leave at least half of the
    /// <paramref name="total"/> rows undecoded.
    /// </summary>
    private static bool Scattered(ScanContext context, DType type, int total)
    {
        ReadOnlySpan<int> selection = context.Selection;
        if (selection.IsEmpty)
        {
            return false;
        }

        long covered = 1;
        int apart = GapOf(type);
        for (int i = 1; i < selection.Length; i++)
        {
            int gap = selection[i] - selection[i - 1];
            covered += gap < apart ? gap : 1;
        }

        return 2 * covered <= total;
    }

    /// <summary>
    /// Decodes this node under <paramref name="fields"/>, letting a struct honour it if it can.
    /// </summary>
    /// <param name="root">The node's parsed array root.</param>
    /// <param name="node">The flat layout node.</param>
    /// <param name="fields">The projection.</param>
    /// <param name="context">The scan context.</param>
    /// <param name="total">The node's row count.</param>
    /// <returns>The canonical node, narrowed to the projection.</returns>
    /// <remarks>
    /// The projection is offered before the decode and the narrowing is applied after it only when
    /// the decode did not take it. Taking it is worth the whole difference: a struct stored as one
    /// array node has no layout to read fields lazily, so without this a scan projecting one column
    /// out of fifty decodes all fifty, which costs about as much as not projecting at all.
    /// </remarks>
    private static int Decoded(
        in ArrayNode root, in LayoutNode node, in FieldMask fields, ScanContext context, int total)
    {
        // A whole projection has nothing to push, and saying so here is what keeps an unprojected
        // scan from allocating the holder at all: these paths are held to a ceiling in bytes.
        if (fields.IsAll)
        {
            return context.Decode.DecodeRoot(in root, node.DType, total, context.KeepEncodings);
        }

        FieldMask outer = context.ExchangePushedFields(fields);
        try
        {
            return context.Decode.DecodeRoot(in root, node.DType, total, context.KeepEncodings);
        }
        finally
        {
            context.ExchangePushedFields(outer);
        }
    }

    /// <summary>Narrows what the decode did not narrow itself.</summary>
    /// <param name="node">The decoded node.</param>
    /// <param name="fields">The projection.</param>
    /// <param name="context">The scan context.</param>
    /// <returns>The node, narrowed to the projection.</returns>
    private static int Narrowed(int node, in FieldMask fields, ScanContext context) =>
        context.FieldsHonoured ? node : MaskProjection.Apply(context.Decode, node, in fields);

    /// <summary>Distinguishes a retained answer from the retained values of the same chunk.</summary>
    private const long AnswerKey = unchecked((long)0x8000_0000_0000_0000);

    /// <summary>
    /// The chunk's answer to the pushed comparison, asked of the encoding once per chunk.
    /// </summary>
    /// <param name="node">The flat layout node.</param>
    /// <param name="context">The scan context carrying the comparison.</param>
    /// <param name="key">The chunk's retention key.</param>
    /// <param name="total">The chunk's row count.</param>
    /// <param name="arena">The arena the answer is retained in.</param>
    /// <param name="answer">The answer's node in <paramref name="arena"/>, one state a row.</param>
    /// <returns><see langword="false"/> when the encoding declined.</returns>
    /// <remarks>
    /// It answers for the whole chunk whatever the caller wants of it, because that is what can be
    /// retained: a chunk spans several batches and several selections, and an answer cut to one of
    /// them would have to be recomputed for the next. The callers window or gather out of it.
    /// </remarks>
    private bool TryRetainedAnswer(
        in LayoutNode node, ScanContext context, long key, int total,
        out CanonicalArena arena, out int answer)
    {
        // A look before a claim: an encoding that declines is asked again by every batch of the
        // chunk, and a claim made and given back each time would churn an entry per batch.
        long answerKey = key ^ AnswerKey;
        if (context.TryPeekRetained(answerKey, out CanonicalArena hit, out int hitNode))
        {
            context.PredicateAnswered = true;
            arena = hit;
            answer = hitNode;
            return true;
        }

        arena = default!;
        answer = -1;

        ArrayNode root = LoadRoot(in node, context);
        ArrayDecoder decoder =
            ArrayDecoderTable.Require(context, root.Encoding, root.EncodingSpecIndex);
        if (!decoder.EvaluatesWithoutFullDecode || !AnswerFits(context, total))
        {
            return false;
        }

        Block<ulong> rented = Blocks.Rent<ulong>(2 * Compute.PredicateBits.WordsOf(Math.Max(total, 1)));
        try
        {
            int words = Compute.PredicateBits.WordsOf(total);
            Compute.PredicateBits bits = new Compute.PredicateBits(rented.AsSpan(0, words), rented.AsSpan(words, words), total);
            if (!decoder.TryEvaluate(context.Decode, in root, node.DType, total, context.PushedPredicate!, ref bits))
            {
                return false;
            }

            // Another lane may have published the answer since the look; otherwise this one is
            // claimed and published. Only the answer itself is retained. Whatever the encoding
            // decoded to reach it -- a dictionary's codes, say -- stays in the batch's arena and
            // dies with the batch, which is what keeps the retained arena the size of one bit a row.
            if (!context.TryGetRetained(answerKey, out CanonicalArena held, out int retained))
            {
                held = context.BeginRetainedDecode();
                retained = -1;
                try
                {
                    retained = Answer(context, ref bits);
                }
                finally
                {
                    context.EndRetainedDecode(retained);
                }
            }

            context.PredicateAnswered = true;
            arena = held;
            answer = retained;
            return true;
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    /// <summary>
    /// Offers the pushed predicate to this node's encoding, and turns an answer into the column.
    /// </summary>
    /// <param name="root">The node's parsed array root.</param>
    /// <param name="node">The flat layout node.</param>
    /// <param name="context">The scan context carrying the predicate.</param>
    /// <param name="total">The node's row count.</param>
    /// <returns>The canonical node holding the answer, or -1 when the encoding declined.</returns>
    /// <remarks>
    /// Asked here because this is where the decoder and the serialized node are both in hand and
    /// the blob has been parsed anyway, which is the same reason
    /// <see cref="ArrayDecoder.SelectsWithoutFullDecodeOf"/> is asked a few lines below. The answer
    /// travels as a <c>Bool</c> column with validity, which is three-valued logic in the canonical
    /// model and needs no new form: true selects, false rejects, null is unknown.
    /// </remarks>
    private static int TryAnswer(
        in ArrayNode root, in LayoutNode node, ScanContext context, int total)
    {
        ArrayDecoder decoder =
            ArrayDecoderTable.Require(context, root.Encoding, root.EncodingSpecIndex);
        if (!decoder.EvaluatesWithoutFullDecode || !AnswerFits(context, total))
        {
            return -1;
        }

        Block<ulong> rented = Blocks.Rent<ulong>(2 * Compute.PredicateBits.WordsOf(Math.Max(total, 1)));
        try
        {
            int words = Compute.PredicateBits.WordsOf(total);
            Compute.PredicateBits bits = new Compute.PredicateBits(rented.AsSpan(0, words), rented.AsSpan(words, words), total);
            if (!decoder.TryEvaluate(context.Decode, in root, node.DType, total, context.PushedPredicate!, ref bits))
            {
                return -1;
            }

            context.PredicateAnswered = true;
            return Answer(context, ref bits);
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    /// <summary>
    /// The reads by granules whose encoding answered a pushed comparison over their rows, over the process, counted only while
    /// a test listens (<see cref="CountRangesAnswered"/>): written by every lane at each such read, its line of cache would be
    /// shared by all of them for an observation no one makes.
    /// </summary>
    internal static long RangesAnswered => Atomic.Read(ref s_rangesAnswered);

    private static long s_rangesAnswered;

    // The tests that listen to RangesAnswered now: a plain read where a range is answered, which no lane writes.
    private static int s_rangesListeners;

    /// <summary>Counts <see cref="RangesAnswered"/> until the scope ends, for a test.</summary>
    internal static CanonicalArena.Listening CountRangesAnswered()
    {
        System.Threading.Interlocked.Increment(ref s_rangesListeners);
        return new CanonicalArena.Listening(static () => System.Threading.Interlocked.Decrement(ref s_rangesListeners));
    }

    /// <summary>
    /// The rows a read by granules answers a pushed comparison over: the batch's, or its selection when that is one range;
    /// false for a selection of several, the rows between which no region holds.
    /// </summary>
    private static bool AnswerRows(ScanContext context, RowRange rows, int length, out int start, out int count)
    {
        if (!context.HasSelection)
        {
            start = (int)rows.Start;
            count = length;
            return true;
        }

        return context.TryGetSelectionRange(out start, out count);
    }

    /// <summary>
    /// Whether an encoding may answer the pushed predicate over a node of <paramref name="rows"/> rows: its working memory, two
    /// bitmaps and at most a state a row, under two bytes a row, held to the read's decompression ceiling as a decode of the
    /// rows is. The count is the file's word: past the ceiling, the encoding is not asked, and the rows are decoded as a read
    /// without the filter decodes them, held to the same ceiling, which reads them or refuses them.
    /// </summary>
    private static bool AnswerFits(ScanContext context, int rows) => 2L * rows <= context.Decode.Options.MaxDecompressedBytes;

    /// <summary>
    /// The encoding's answer to the pushed predicate over rows <c>[start, start + count)</c> of the node alone
    /// (<see cref="ArrayDecoder.TryEvaluateRange"/>), as <see cref="TryAnswer"/> turns one into the column; -1 when it declined.
    /// </summary>
    private static int RangeAnswer(in ArrayNode root, in LayoutNode node, ScanContext context, int total, int start, int count)
    {
        ArrayDecoder decoder = ArrayDecoderTable.Require(context, root.Encoding, root.EncodingSpecIndex);
        if (!decoder.EvaluatesWithoutFullDecode || !AnswerFits(context, total))
        {
            return -1;
        }

        Block<ulong> rented = Blocks.Rent<ulong>(2 * Compute.PredicateBits.WordsOf(Math.Max(count, 1)));
        try
        {
            int words = Compute.PredicateBits.WordsOf(count);
            Compute.PredicateBits bits = new Compute.PredicateBits(rented.AsSpan(0, words), rented.AsSpan(words, words), count);
            if (!decoder.TryEvaluateRange(context.Decode, in root, node.DType, total, start, count, context.PushedPredicate!, ref bits))
            {
                return -1;
            }

            if (s_rangesListeners > 0)
            {
                Atomic.Increment(ref s_rangesAnswered);
            }

            context.PredicateAnswered = true;
            return Answer(context, ref bits);
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    /// <summary>Builds the <c>Bool</c> column an encoding's answer means: its truth, and its known rows as validity.</summary>
    /// <param name="context">The scan context owning the arena.</param>
    /// <param name="bits">The answer.</param>
    /// <returns>The canonical node's index.</returns>
    /// <remarks>
    /// The second bitmap only when a row is unknown: a comparison over a column with no null
    /// answers no unknown, and a validity bitmap nobody needs is a block allocated for nothing.
    /// </remarks>
    internal static int Answer(ScanContext context, ref Compute.PredicateBits bits)
    {
        Arrays.CanonicalArena arena = context.Canonical;
        int total = bits.Rows;
        int bytes = Math.Max(bits.Truth.Length, 1) * sizeof(ulong);
        VortexBuffer truth = arena.AllocateUninitialized(bytes, sizeof(ulong), out Span<byte> truthBytes);
        Span<ulong> truthWords = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(truthBytes);
        truthWords[0] = 0;
        bits.Truth.CopyTo(truthWords);

        Validity validity = Validity.NonNullable;
        if (bits.Unknown)
        {
            VortexBuffer known = arena.AllocateUninitialized(bytes, sizeof(ulong), out Span<byte> knownBytes);
            Span<ulong> knownWords = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(knownBytes);
            knownWords[0] = 0;
            bits.Known.CopyTo(knownWords);
            validity = Validity.Bitmap(arena.AddBool(
                context.Types.Bool(Types.Nullability.NonNullable), total, Validity.NonNullable,
                known, 0));
        }

        return arena.AddBool(
            context.Types.Bool(bits.Unknown ? Types.Nullability.Nullable : Types.Nullability.NonNullable),
            total, validity, truth, 0);
    }

    /// <summary>Lets the encoding take the wanted rows itself, without materializing the node.</summary>
    private static int Push(
        in ArrayNode root, in LayoutNode node, in FieldMask fields, ScanContext context, int total)
    {
        // Counted like the whole-node decodes above: what a positional take materializes is its
        // selection, and a decode no instrument counts is a decode nobody sees.
        Decoded(context, context.SelectionCount);
        int taken = context.Decode.DecodeRootSelected(
            in root, node.DType, total, context.Selection, context.KeepEncodings);
        return MaskProjection.Apply(context.Decode, taken, in fields);
    }

    /// <summary>Gathers <see cref="ScanContext.Selection"/> out of a retained whole-node decode.</summary>
    /// <remarks>
    /// <para>
    /// Two steps and only the second moves bytes: the window is a full-width view onto the retained
    /// storage - records, no memory traffic, the property <see cref="CanonicalSlice.SliceAcross"/>
    /// exists for - and the gather then materializes exactly the wanted rows. The result borrows the
    /// retained arena, which <see cref="ScanContext.TryGetRetained"/> has just made un-evictable for
    /// the rest of this batch.
    /// </para>
    /// <para>
    /// The pruned paths hand this a range every time, which is sliced rather than copied, and never
    /// written out as indices.
    /// </para>
    /// </remarks>
    /// <summary>The chunk decoded whole: found retained, or decoded now into the arena that retains it.</summary>
    /// <param name="root">The chunk's parsed root.</param>
    /// <param name="node">The flat layout node.</param>
    /// <param name="context">The scan context.</param>
    /// <param name="total">The node's row count.</param>
    /// <param name="key">The chunk's retention key.</param>
    /// <param name="retained">The chunk's node in the returned arena.</param>
    /// <returns>The arena holding the chunk.</returns>
    private static CanonicalArena Retained(
        in ArrayNode root, in LayoutNode node, ScanContext context, int total, long key, out int retained)
    {
        if (context.TryGetRetained(key, out CanonicalArena held, out retained))
        {
            return held;
        }

        Decoded(context, total);
        held = context.BeginRetainedDecode();
        retained = -1;
        try
        {
            retained = context.Decode.DecodeRoot(in root, node.DType, total, context.KeepEncodings);
        }
        finally
        {
            context.EndRetainedDecode(retained);
        }

        return held;
    }

    private static int Gather(
        CanonicalArena held, int retained, in FieldMask fields, ScanContext context, int total)
    {
        if (context.TryGetSelectionRange(out int first, out int count))
        {
            return Narrowed(
                CanonicalSlice.SliceAcross(held, context.Canonical, retained, first, count), in fields, context);
        }

        int whole = CanonicalSlice.SliceAcross(held, context.Canonical, retained, 0, total);
        int taken = Compute.CanonicalFilter.Apply(context.Canonical, whole, context.Selection);
        return Narrowed(taken, in fields, context);
    }

    /// <summary>
    /// The root of this layout's array blob: parsed by an earlier batch that read the same segment
    /// bytes, or parsed now into a node arena of the scan's.
    /// </summary>
    /// <remarks>
    /// The contained array's dtype is exactly the node's and its length exactly the node's row
    /// count; neither is carried by the array blob itself.
    /// </remarks>
    /// <param name="node">The flat layout node.</param>
    /// <param name="context">The scan context owning the node arenas.</param>
    /// <returns>The root of the parsed blob.</returns>
    private ArrayNode LoadRoot(scoped in LayoutNode node, ScanContext context)
    {
        // A bufferless tree is the array whole: no segment was asked for, and an empty one stands
        // in, which the kept blob of this node matches as well as any.
        VortexBuffer segment = node.Bufferless ? default : SegmentBuffer(in node, 0, context);
        if (context.TakeBlobArena(node.Index, segment))
        {
            return context.Nodes.Root;
        }

        FlatLayoutMetadata metadata = FlatLayoutMetadata.Read(node.Metadata);
        if (metadata.HasArrayEncodingTree)
        {
            context.Decode.LoadBlob(metadata.ArrayEncodingTree, segment);
        }
        else
        {
            context.Decode.LoadBlob(segment);
        }

        // The blob's own for as long as it is kept: a node is read of the arena that holds it, whichever was loaded since.
        context.Nodes.SegmentAt = node.Bufferless ? -1 : (long)SpecOf(in node, 0).Offset;
        context.RememberBlob(node.Index, segment);
        return context.Nodes.Root;
    }
}
