using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using ManagedCompressions.Zstd;
using Vorticity.Buffers;
using Vorticity.File;
using Vorticity.IO;
using Vorticity.Types;

namespace Vorticity.Arrays;

/// <summary>
/// Everything one decode flow owns: the three per-batch arenas, the scalar store, the dtype
/// arena, the read options and the file's encoding table.
/// </summary>
/// <remarks>
/// <para>
/// Not thread-safe, deliberately. A context is affine to a single consumer and is never shared:
/// concurrent scans over one open <see cref="VortexFile"/> are supported and expected, and each
/// concurrent split gets its own context, with its own arenas.
/// </para>
/// <para>
/// Every index this context hands out - an <see cref="ArrayNodeArena"/> node index, a
/// <see cref="CanonicalArena"/> node index - is meaningful only until the next
/// <see cref="ResetBatch"/>. Never store one in a field or across a batch boundary.
/// </para>
/// </remarks>
internal sealed class ScanContext : IDisposable
{
    private VortexFile? _file;
    private ArrayEncodingId[] _arrayEncodings;
    private string[] _arrayEncodingIds;
    private bool _disposed;

    /// <summary>The arena capacity a context that will decode batches starts from.</summary>
    private const int ScanCapacity = 64;

    /// <summary>
    /// The arena capacity for a context that reads metadata and nothing else.
    /// </summary>
    /// <remarks>
    /// A zone map is a struct of a few aggregate columns with one row per zone, and the context
    /// that reads it is thrown away straight afterwards. Sized for a batch instead, the three
    /// arenas that take a capacity -- <see cref="ArrayNodeArena"/>, <see cref="CanonicalArena"/>
    /// and <see cref="DTypeArena"/> -- dominate everything pruning costs over not pruning.
    ///
    /// Eight rather than four, because the arenas double when they fill and a zone map of a struct
    /// with three aggregates already needs five or six nodes: undersizing would trade one
    /// allocation for two. Nothing about correctness depends on the number -- an arena that fills
    /// grows -- so this is a starting point and not a bound.
    /// </remarks>
    internal const int MetadataCapacity = 8;

    /// <summary>Creates a scan context over an open file.</summary>
    /// <param name="file">The file being scanned; its encoding table and read options are copied in.</param>
    /// <exception cref="ArgumentNullException"><paramref name="file"/> is null.</exception>
    public ScanContext(VortexFile file)
        : this(file, ScanCapacity)
    {
    }

    /// <summary>
    /// A context that a pool keeps from one scan to the next, whose batches keep the names of the
    /// retained nodes lent to them: see <see cref="RetainingArena"/>.
    /// </summary>
    /// <param name="file">The file the first scan reads.</param>
    internal static ScanContext Pooled(VortexFile file) =>
        new ScanContext(file, ScanCapacity, retaining: true) { KeepsBlobs = true };

    /// <summary>Creates a scan context whose arenas start at <paramref name="capacity"/>.</summary>
    /// <param name="file">The file being scanned.</param>
    /// <param name="capacity">Initial node capacity; see <see cref="MetadataCapacity"/>.</param>
    /// <param name="retaining">Whether the batch's arena is a <see cref="RetainingArena"/>.</param>
    internal ScanContext(VortexFile file, int capacity, bool retaining = false)
    {
        ArgumentNullException.ThrowIfNull(file);
        _file = file;
        Options = file.ReadOptions;

        int count = file.ArrayEncodingCount;
        _arrayEncodings = count == 0 ? [] : new ArrayEncodingId[count];

        // Deliberately not materialized. VortexFile keeps only each id's location in the footer,
        // because FlatBuffers strings may be shared: a footer may legally point a great many spec
        // entries at one long id, so interning them all would allocate orders of magnitude more
        // than reading the file costs. Interning them here instead would move that cost onto the
        // first scan and multiply it by the degree of parallelism, because every lane builds its
        // own context. The four-byte resolved ids below are bounded; the text is fetched from the
        // file only by a throw site.
        _arrayEncodingIds = [];
        for (int i = 0; i < count; i++)
        {
            _arrayEncodings[i] = file.GetArrayEncoding(i);
        }

        Scalars = new ScalarStore();

        // A context that decodes batches starts its tree buffer at the largest array tree such a
        // context of the file has loaded: a lane whose first decode of its own comes late in the
        // scan, every earlier chunk having been decoded by another lane, would otherwise grow it
        // then. A context that reads metadata loads other trees and is thrown away, so it neither
        // takes the hint nor gives one.
        _notesTrees = capacity >= ScanCapacity;
        _scratchNodes = new ArrayNodeArena(capacity, _notesTrees ? file.LargestArrayTree : 0);
        // Kept until a scan takes the context and names its own account (ScanContexts.Rent).
        _batchCanonical = retaining ? new RetainingArena(MemoryAccount.Kept, capacity) : new CanonicalArena(capacity, MemoryAccount.Kept);

        // Deliberately not sized from the arena capacity. A batch registers one segment per leaf it
        // reads, which the set's own default already covers, so widening it to the arena capacity
        // would cost the extra slots on every read and avoid no growth. Sizing it from the
        // projection's leaf count would only pay off on a file wide enough to grow it.
        Segments = new SegmentRequestSet();
        Decode = new ArrayDecodeContext(this);
    }

    /// <summary>
    /// Creates a scan context detached from any file, over an explicit encoding table.
    /// </summary>
    /// <param name="arrayEncodingIds">
    /// The footer's <c>array_specs</c>, in order: entry <c>i</c> is what a node's
    /// <c>encoding == i</c> names. Over-reporting is normal and never an error: a writer may
    /// pre-populate every id its edition permits, whether or not the file uses them.
    /// </param>
    /// <param name="options">Read-time policy; <see cref="VortexReadOptions.Default"/> when null.</param>
    /// <remarks>
    /// This is the constructor tests and tools use. <see cref="File"/> throws for a context built
    /// this way; everything else behaves identically.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An entry of <paramref name="arrayEncodingIds"/> is null.</exception>
    public ScanContext(ReadOnlySpan<string> arrayEncodingIds, VortexReadOptions? options = null)
    {
        _file = null;
        Options = options ?? VortexReadOptions.Default;

        int count = arrayEncodingIds.Length;
        _arrayEncodings = count == 0 ? [] : new ArrayEncodingId[count];
        _arrayEncodingIds = count == 0 ? [] : new string[count];

        // Hoisted out of the loop: a stackalloc inside one would grow the frame per iteration.
        Span<byte> scratch = stackalloc byte[64];
        for (int i = 0; i < count; i++)
        {
            string id = arrayEncodingIds[i] ?? throw new ArgumentNullException(nameof(arrayEncodingIds));
            _arrayEncodingIds[i] = id;

            // One transcode per entry, once per scan: the ids are tens of entries and the matcher
            // itself never allocates.
            int byteCount = Encoding.UTF8.GetByteCount(id);
            Span<byte> utf8 = byteCount <= scratch.Length ? scratch : new byte[byteCount];
            int written = Encoding.UTF8.GetBytes(id, utf8);
            _arrayEncodings[i] = EncodingRegistry.ResolveArray(utf8[..written]);
        }

        Scalars = new ScalarStore();
        _scratchNodes = new ArrayNodeArena();
        _batchCanonical = new CanonicalArena(64, MemoryAccount.Kept);
        Segments = new SegmentRequestSet();
        Decode = new ArrayDecodeContext(this);
    }

    /// <summary><see langword="true"/> when this context was built over a <see cref="VortexFile"/>.</summary>
    public bool HasFile => _file is not null;

    private readonly bool _notesTrees;

    /// <summary>Tells the file how large an array tree this context has loaded, for the contexts made after it.</summary>
    /// <remarks>
    /// The buffer a new context would grow to for the tree loaded, not the buffer this one holds: a
    /// pooled context keeps its buffer from one file to the next, and the buffer a file of wide trees
    /// grew made every new context of a file of small ones start at its size, 4 KiB where 1 KiB
    /// served, after a scan of uuids.
    /// </remarks>
    internal void NoteArrayTree()
    {
        if (_notesTrees)
        {
            _file!.NoteArrayTree(ArrayNodeArena.TreeBufferFor(Nodes.TreeLength));
        }
    }

    /// <summary>The rows selected, a block its exchanger rented and gives back; the default when no selection is in force.</summary>
    private Block<int> _selection;
    private int _selectionCount;

    /// <summary>
    /// The first row of a selection set as a range and not written out yet, whose rows
    /// <see cref="_selection"/> will hold once a reader asks for them one by one; -1 otherwise.
    /// </summary>
    private int _selectionStart = -1;

    /// <summary>The file being scanned.</summary>
    /// <exception cref="InvalidOperationException">The context was built detached from a file.</exception>
    public VortexFile File => _file ?? ThrowDetached();

    /// <summary>Read-time policy for this scan.</summary>
    public VortexReadOptions Options { get; private set; }

    /// <summary>
    /// The pool the context goes back to when a batch that took it over is disposed (<see cref="RecordBatch.Adopt"/>), the
    /// pool of contexts over an encoding table that lent it; null for a context disposed with its batch.
    /// </summary>
    internal ScanContexts? Home { get; set; }

    /// <summary>
    /// The arena every DType derived during decoding is built in: the validity child's
    /// non-nullable <c>Bool</c>, a <c>Primitive(ptype, NonNullable)</c> read out of metadata, and
    /// so on.
    /// </summary>
    /// <remarks>
    /// It is deliberately <em>not</em> the file's arena. A <see cref="DTypeArena"/> mutates when it
    /// is asked for a node it does not already hold, and two concurrent scans deriving into one
    /// arena would race on its arrays. Structural equality and hashing work across arenas, so a
    /// DType built here compares equal to the schema's. It is not cleared per batch: the arena
    /// deduplicates, and the set of derivable dtypes is bounded by the schema's shape.
    /// <para>
    /// It is made by the first dtype a scan of the context derives, and kept with the context from
    /// scan to scan, where it only grows: no node is changed or cleared, so a dtype a batch carries
    /// past its scan, a copy the caller owns, stays readable while later scans derive beside it,
    /// which only one scan at a time does. Made anew at each scan, the contexts' arenas were some 7 %
    /// of what the warm mix at 32 clients left its collections to copy (2026-11-08).
    /// </para>
    /// </remarks>
    public DTypeArena Types => _types ??= new DTypeArena();

    private DTypeArena? _types;

    /// <summary>
    /// The plans of the shredded variants this context's decodes put back together, which the next batch's decodes take
    /// again (<see cref="Types.Variants.ShreddedVariant.For"/>); each kept with the arena of <see cref="Types"/> it was made in.
    /// </summary>
    internal Types.Variants.ShreddedVariant.ShreddedPlans? ShreddedPlans;

    /// <summary>
    /// The batch's scalar store. Cleared by <see cref="ResetBatch"/>, so a
    /// <see cref="ScalarValue"/> read out of one batch is meaningless in the next - the same
    /// lifetime rule the arenas follow.
    /// </summary>
    public ScalarStore Scalars { get; }

    /// <summary>
    /// One <see cref="ArrayNodeRecord"/> per serialized node, plus the resolved buffer table, of the
    /// blob loaded last in the batch in flight: a flat layout's blob kept from one batch to the next
    /// (see <see cref="TakeBlobArena"/>), or the arena <see cref="ResetBatch"/> clears.
    /// </summary>
    public ArrayNodeArena Nodes => _memory?.Blobs?.Current ?? _scratchNodes;

    /// <summary>The arena a blob not kept is loaded into, cleared per batch.</summary>
    private readonly ArrayNodeArena _scratchNodes;

    /// <summary>
    /// Whether this context keeps the blobs of the flat layouts its batches read parsed from one
    /// batch to the next: a context the scans take from their pool and give back, whose kept arenas
    /// serve every scan it serves after.
    /// </summary>
    internal bool KeepsBlobs { get; set; }

    /// <summary>
    /// Makes current the node arena holding flat layout <paramref name="layout"/>'s blob as parsed
    /// from <paramref name="segment"/>, when this context keeps blobs; or, when none does, the arena
    /// to load it into, which the caller then does and <see cref="RememberBlob"/>s.
    /// </summary>
    /// <param name="layout">The flat layout's index in the layout tree.</param>
    /// <param name="segment">Its segment, as the batch in flight holds it.</param>
    /// <returns>Whether <see cref="Nodes"/> holds the blob parsed.</returns>
    internal bool TakeBlobArena(int layout, VortexBuffer segment)
    {
        if (!KeepsBlobs)
        {
            return false;
        }

        KeptBlobs blobs = (_memory ??= new BatchMemory()).Blobs ??= new KeptBlobs();
        return blobs.Take(layout, segment, _notesTrees ? _file!.LargestArrayTree : 0);
    }

    /// <summary>Records that the blob just loaded into <see cref="Nodes"/> is flat layout <paramref name="layout"/>'s, parsed from <paramref name="segment"/>.</summary>
    /// <param name="layout">The flat layout's index in the layout tree.</param>
    /// <param name="segment">The segment the blob was parsed from.</param>
    internal void RememberBlob(int layout, VortexBuffer segment) => _memory?.Blobs?.RememberCurrent(layout, segment);

    /// <summary>Forgets which blob <see cref="Nodes"/> holds, before one is loaded into it.</summary>
    internal void ForgetBlob() => _memory?.Blobs?.ForgetCurrent();

    /// <summary>
    /// Whether the current kept blob's root decodes a range of its rows and materializes them, once
    /// a flat reader has asked; null before, and always when no kept blob is current.
    /// </summary>
    internal bool? BlobRanged
    {
        get => _memory?.Blobs?.CurrentRanged;
        set
        {
            if (_memory?.Blobs is { } blobs)
            {
                blobs.CurrentRanged = value;
            }
        }
    }

    /// <summary>One record per decoded node.</summary>
    /// <remarks>
    /// Usually the batch's arena, and briefly not. A chunk larger than a batch is decoded into the
    /// arena that will retain it, so no copy is needed to move it there --
    /// <see cref="BeginRetainedDecode"/> redirects this property for the duration of that one
    /// decode and <see cref="EndRetainedDecode"/> puts it back. The redirect is never observable
    /// from outside a single <c>LayoutReader.Execute</c> call, and every node the redirected decode
    /// produces is reachable only through the index that call returns. A decode that builds its
    /// rows a slice at a time redirects it too, at an arena it clears between slices
    /// (<see cref="BeginSlice"/>), until a retained decode it begins takes it over.
    /// </remarks>
    public CanonicalArena Canonical =>
        _child?.Arena ??
        (_memory is { Slicing: true } memory && memory.SliceBuilding == _building ? memory.Slice! : _building?.Arena ?? _batchCanonical);

    /// <summary>The batch's own arena, which <see cref="ResetBatch"/> clears.</summary>
    private readonly CanonicalArena _batchCanonical;

    /// <summary>
    /// Whom the context's blocks are counted for from now on, its batch's, its retained chunks' and its slices': the scan it
    /// serves, set as a scan takes the context. A block rented before keeps the account it was rented under.
    /// </summary>
    internal MemoryAccount Account
    {
        get => _batchCanonical.Account;
        set
        {
            _batchCanonical.Account = value;
            Segments.Account = value;
            if (Along?.Own is { } own)
            {
                own.Account = value;
            }

            if (_memory?.Slice is { } slice)
            {
                slice.Account = value;
            }
        }
    }

    /// <summary>
    /// Set while a chunk is being decoded straight into the arena that will retain it: the entry it
    /// will become, which gathers the segments the decode depends on as it runs.
    /// </summary>
    private RetainedChunk? _building;

    /// <summary>
    /// Set while a child of the node being decoded into <see cref="_building"/> is decoded into an
    /// arena of its own, to be lent to every entry of the chunk that reads it.
    /// </summary>
    private RetainedChunk? _child;

    /// <summary>The claim this context holds on such a child, not decoded yet, or null.</summary>
    private RetainedChunk? _childClaim;

    /// <summary>
    /// The <see cref="Vorticity.Buffers.SegmentOwner"/> references for this batch's segments. Exactly one refcount
    /// per segment per batch: the source hands back an owner whose count already includes this
    /// reference, and <see cref="SegmentRequestSet.Release"/> drops it once. Decoders never
    /// <c>Retain</c> or <c>Release</c>.
    /// </summary>
    public SegmentRequestSet Segments { get; }

    /// <summary>The decode facade handed to every decoder.</summary>
    public ArrayDecodeContext Decode { get; }

    /// <summary>Maps a wire <c>u16</c> encoding spec index to a resolved id.</summary>
    public ReadOnlySpan<ArrayEncodingId> ArrayEncodings => _arrayEncodings;

    /// <summary>How many entries the footer's <c>array_specs</c> declared.</summary>
    public int ArrayEncodingCount => _arrayEncodings.Length;

    /// <summary>
    /// The id text of encoding spec <paramref name="specIndex"/>, for a diagnostic message.
    /// </summary>
    /// <remarks>
    /// Materialized on demand, never at construction: see the file-backed constructor. The file
    /// owns its footer window for its whole life, so a throw site can always ask it for one id -
    /// which is exactly what <see cref="VortexFile.GetArrayEncodingId"/> exists to do. Callers on
    /// a decode path must therefore reach the decoder through
    /// <c>ArrayDecoderTable.Require</c>, which asks for the text only when it is about to throw.
    /// </remarks>
    /// <param name="specIndex">The wire <c>u16</c>.</param>
    /// <returns>The id, or a placeholder when the index is outside the declared table.</returns>
    public string GetArrayEncodingIdText(int specIndex)
    {
        if (_file is not null)
        {
            return (uint)specIndex < (uint)_arrayEncodings.Length
                ? _file.GetArrayEncodingId(specIndex)
                : Placeholder(specIndex);
        }

        return (uint)specIndex < (uint)_arrayEncodingIds.Length
            ? _arrayEncodingIds[specIndex]
            : Placeholder(specIndex);
    }

    private static string Placeholder(int specIndex) =>
        "<encoding spec " + specIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) + ">";

    /// <summary>
    /// The rows wanted out of the batch, in the coordinate space of the <c>Execute</c> call that is
    /// running, or empty for "every row".
    /// </summary>
    /// <remarks>
    /// Carried on the context rather than passed as a parameter, because `LayoutReader.Execute` is
    /// a public extension point: threading a new argument through it would be a breaking change
    /// for an out-of-tree reader, and every reader already receives the context.
    ///
    /// The coordinate space is the invariant. The selection lives in exactly the space its sibling
    /// `rows` argument lives in, so a reader that re-bases `rows` must re-base this too, and a
    /// reader that passes `rows` through unchanged passes this through by doing nothing. Only
    /// `vortex.chunked` re-partitions rows; struct, zoned and flat do not.
    /// </remarks>
    internal ReadOnlySpan<int> Selection
    {
        get
        {
            if (_selectionStart >= 0)
            {
                WriteSelectionRange();
            }

            return _selection.AsSpan(0, _selectionCount);
        }
    }

    /// <summary>Whether a selection is in force for this batch.</summary>
    internal bool HasSelection => !_selection.IsDefault;

    /// <summary>
    /// The row of the selection's sibling space its entries count from: 0, an entry naming its row itself, but at the root
    /// of a split whose rows lie past 2^31, the rows of a file of billions, whose entries count from the split's first
    /// row, an int short of naming them. Only a reader that re-bases the selection per child reads it, which is the one
    /// a node of so many rows is (<c>vortex.chunked</c>).
    /// </summary>
    internal long SelectionBase => _selectionBase;

    private long _selectionBase;

    /// <summary>How many rows the selection names, without writing out a selection set as a range.</summary>
    internal int SelectionCount => _selectionCount;

    /// <summary>
    /// The selection as a range of rows, when it is one: set as a range, or written out and every
    /// row between its first and its last. A reader that slices or decodes a range asks this before
    /// <see cref="Selection"/>, so that a range is never written out for nothing.
    /// </summary>
    /// <param name="first">The first row.</param>
    /// <param name="count">How many rows.</param>
    /// <returns>Whether the selection is a range of at least one row.</returns>
    internal bool TryGetSelectionRange(out int first, out int count)
    {
        count = _selectionCount;
        if (_selectionStart >= 0)
        {
            first = _selectionStart;
            return count > 0;
        }

        if (!_selection.IsDefault && count > 0 && _selection[count - 1] - _selection[0] + 1 == count)
        {
            first = _selection[0];
            return true;
        }

        first = 0;
        return false;
    }

    /// <summary>The first and the last row the selection names, without writing out a range.</summary>
    /// <param name="first">The first row.</param>
    /// <param name="last">The last row.</param>
    /// <returns>Whether the selection names any row.</returns>
    internal bool TryGetSelectionBounds(out int first, out int last)
    {
        int count = _selectionCount;
        if (count <= 0 || _selection.IsDefault)
        {
            first = 0;
            last = -1;
            return false;
        }

        if (_selectionStart >= 0)
        {
            first = _selectionStart;
            last = _selectionStart + count - 1;
            return true;
        }

        first = _selection[0];
        last = _selection[count - 1];
        return true;
    }

    /// <summary>Writes out the selection set as a range, into the buffer it came with.</summary>
    private void WriteSelectionRange()
    {
        Span<int> rows = _selection.AsSpan(0, _selectionCount);
        int start = _selectionStart;
        int i = 0;
        if (Vector128.IsHardwareAccelerated && rows.Length >= Vector128<int>.Count)
        {
            ref int first = ref MemoryMarshal.GetReference(rows);
            Vector128<int> step = Vector128.Create(Vector128<int>.Count);
            Vector128<int> next = Vector128.Create(start) + Vector128<int>.Indices;
            for (; i <= rows.Length - Vector128<int>.Count; i += Vector128<int>.Count)
            {
                next.StoreUnsafe(ref first, (nuint)i);
                next += step;
            }
        }

        for (; i < rows.Length; i++)
        {
            rows[i] = start + i;
        }

        _selectionStart = -1;
    }

    /// <summary>
    /// The scan's mask of live blocks, in the file's row coordinates, or
    /// <see langword="null"/> when every block is live.
    /// </summary>
    /// <remarks>
    /// Per scan, not per batch: set once by the enumerator and never touched by
    /// <see cref="ResetBatch"/>. Carried on the context for the same reason the selection is --
    /// <c>LayoutReader.Execute</c> is a public extension point. Unlike the selection it is not
    /// re-based: a reader that re-partitions rows (<c>vortex.chunked</c>) clears it for its
    /// children and expresses what it means in the selection instead, so that a reader below it
    /// never reads file coordinates as its own. A reader that sees it set may take its
    /// <c>rows</c> to be file rows.
    /// </remarks>
    internal Compute.BlockMask? LiveBlocks { get; set; }

    /// <summary>
    /// The scan's metrics sink, or <see langword="null"/> when nobody asked. Per
    /// scan like <see cref="LiveBlocks"/>: set once per lane, never by <see cref="ResetBatch"/>,
    /// and the readers add to it what they materialize.
    /// </summary>
    internal Scanning.ScanCounters? Metrics { get; set; }

    /// <summary>
    /// Whether a column's own node may stay a dictionary or run-end node rather than be decoded to
    /// canonical form. Per scan like <see cref="Metrics"/>, false unless the consumer reads the
    /// encoded form; a layout reader clears it for a child that is not its rows, since a codes or
    /// offsets child is read as plain values.
    /// </summary>
    internal bool KeepEncodings { get; set; }

    /// <summary>
    /// The chunks of the variant columns the scan reads through some shredded keys alone, per scan
    /// like <see cref="Metrics"/>; null when it reads every chunk whole.
    /// </summary>
    internal Indexes.VariantKeyReads? VariantKeys { get; set; }

    /// <summary>
    /// Whether a shredded variant column is handed back as its shredding holds it, the standard's group of its storage and its
    /// typed columns, rather than put back together: a census of its paths reads it so (<see cref="Types.Variants.ApartCensus"/>).
    /// Per scan like <see cref="Metrics"/>.
    /// </summary>
    internal bool VariantsApart { get; set; }

    /// <summary>
    /// The top-level keys of a shredded variant column a read of it as its shredding holds it decodes, those the column's
    /// directory names in the rows read; null for every key. Behind the pushed holder, which a scan that sets none never makes.
    /// </summary>
    internal Types.Variants.ApartKeys? ApartKeys
    {
        get => _pushed?.ApartKeys;
        set
        {
            if (value is not null || _pushed is not null)
            {
                (_pushed ??= new Pushed()).ApartKeys = value;
            }
        }
    }

    /// <summary>
    /// The chunks of variant columns the scan takes as their file's shredding holds them, beside the rows it puts back
    /// together, for a consumer that writes them under a shredding of its own (<see cref="Types.Variants.VariantTake"/>);
    /// null for none. Behind the pushed holder, as <see cref="ApartKeys"/>.
    /// </summary>
    internal Types.Variants.TakenVariants? TakenVariants
    {
        get => _pushed?.Taken;
        set
        {
            if (value is not null || _pushed is not null)
            {
                (_pushed ??= new Pushed()).Taken = value;
            }
        }
    }

    /// <summary>
    /// What the scan's consumer reserves its memory in before the scan takes it (<see cref="MemoryReserve"/>), a
    /// compaction's input; null for a scan that reserves nothing. Behind the pushed holder, as <see cref="TakenVariants"/>.
    /// </summary>
    internal MemoryReserve? Reserve
    {
        get => _pushed?.Reserve;
        set
        {
            if (value is not null || _pushed is not null)
            {
                (_pushed ??= new Pushed()).Reserve = value;
            }
        }
    }

    /// <summary>
    /// Reserves <paramref name="bytes"/> for what the decode under way is about to hold past its batch, a child it decodes
    /// whole, at the size its header says: nothing for a scan that reserves nothing. Never waits: a reserve that does not
    /// hold them stops the decode, which the split's loop runs again once they are reserved
    /// (<see cref="VortexMemoryException.ShortOfRoom"/>), before a byte of the child was decoded.
    /// </summary>
    /// <exception cref="VortexMemoryException">The reserve does not hold them now.</exception>
    internal void RaiseFor(long bytes)
    {
        if (bytes <= 0 || _pushed is not { Reserve: { } reserve } pushed)
        {
            return;
        }

        if (!reserve.TryRaise(bytes))
        {
            VortexMemoryException refused = Account.Refused(bytes);
            refused.ShortOfRoom = bytes;
            throw refused;
        }

        pushed.Raised += bytes;
    }

    /// <summary>
    /// The bytes of the blocks the context's batch holds, those its batch before left idle for the next among them
    /// (<see cref="ResetBatch"/> keeps them): what a batch decoded here does not take anew.
    /// </summary>
    internal long BatchBlocksHeld => _batchCanonical.HeldBytes(out _);

    /// <summary>
    /// Gives the pool back the blocks the context kept of its batch before, once that batch is reset: what a job short of
    /// room has its inputs' idle lanes do, a batch decoded here renting them anew.
    /// </summary>
    internal void LetBatchBlocksGo() => _batchCanonical.Reset();

    /// <summary>What the split under way reserved through the context and has not closed (<see cref="RaiseFor"/>), taken to close it: 0 after.</summary>
    internal long TakeRaised()
    {
        if (_pushed is not { Raised: > 0 } pushed)
        {
            return 0;
        }

        long raised = pushed.Raised;
        pushed.Raised = 0;
        return raised;
    }

    /// <summary>
    /// What takes the variant of the chunk a flat layout decodes next as its shredding holds it; null clears it, which the
    /// reader does after the decode.
    /// </summary>
    internal Types.Variants.VariantTake? TakeNext
    {
        set
        {
            if (value is not null || _pushed is not null)
            {
                (_pushed ??= new Pushed()).TakeNext = value;
            }
        }
    }

    /// <summary>Takes <see cref="TakeNext"/>, clearing it, so that no variant decoded below the one that takes it is taken so.</summary>
    internal Types.Variants.VariantTake? TakeTaken()
    {
        if (_pushed is not { TakeNext: { } take } pushed)
        {
            return null;
        }

        pushed.TakeNext = null;
        return take;
    }

    /// <summary>
    /// Whether the scan reads a few rows of each chunk it reads, a part of a file's rows read again: a decoder then decodes
    /// of a child that every range of its node reads whole the part the range reads, where a scan of many ranges of the node
    /// decodes the child once for all of them. Behind the pushed holder, as <see cref="ApartKeys"/>.
    /// </summary>
    internal bool FewRowsOfChunks
    {
        get => _pushed is { FewRowsOfChunks: true };
        set
        {
            if (value || _pushed is not null)
            {
                (_pushed ??= new Pushed()).FewRowsOfChunks = value;
            }
        }
    }

    /// <summary>
    /// Tells the rows of the file the scan reads: those of its plan, <paramref name="scanned"/>, and of them those of
    /// <paramref name="take"/> when there is one, in the blocks <see cref="LiveBlocks"/> holds. Nothing is kept of a scan that
    /// reads its file whole, which a full scan's context allocates nothing for. The split in flight is read as if
    /// <paramref name="alone"/>: the first of a walk that stops once it has its rows, which that split mostly holds.
    /// </summary>
    internal void Reads(RowRange scanned, Scanning.RowSelection? take, bool alone)
    {
        long rowCount = File.RowCount;
        if (_pushed?.Reach is { } kept)
        {
            kept.Set(scanned, take, LiveBlocks is not null, rowCount, alone);
        }
        else if (alone || take is not null || LiveBlocks is not null || scanned.Length < rowCount)
        {
            ((_pushed ??= new Pushed()).Reach = new ScanReach()).Set(scanned, take, LiveBlocks is not null, rowCount, alone);
        }
    }

    /// <summary>
    /// Tells what the pass in flight reads of the rows <see cref="Reads"/> told, <paramref name="perMille"/> of a thousand: the
    /// rows a filter kept of a split it judged first. <see cref="ScanReach.Mille"/> once the pass is over.
    /// </summary>
    internal void ReadsKept(int perMille)
    {
        if (_pushed?.Reach is { } kept)
        {
            kept.KeptPerMille = perMille;
        }
        else if (perMille < ScanReach.Mille)
        {
            ScanReach reach = (_pushed ??= new Pushed()).Reach = new ScanReach();
            reach.Set(new RowRange(0, File.RowCount), take: null, LiveBlocks is not null, File.RowCount, alone: false);
            reach.KeptPerMille = perMille;
        }
    }

    /// <summary>
    /// What the scan reads of its file, for the chunked reader of a column, whose rows are the file's; null for one that reads
    /// it whole, and under a chunk, whose own rows a reader then counts.
    /// </summary>
    internal ScanReach? Reach => _pushed is { InChunk: false, Reach: { IsWhole: false } reach } ? reach : null;

    /// <summary>How much of the chunk being executed the scan reads.</summary>
    internal ChunkShare Share => _pushed?.Share ?? ChunkShare.Whole;

    /// <summary>Enters a chunk the scan reads <paramref name="share"/> of.</summary>
    internal void EnterChunk(ChunkShare share)
    {
        Pushed held = _pushed!;
        held.InChunk = true;
        held.Share = share;
    }

    /// <summary>Leaves the chunk <see cref="EnterChunk"/> entered.</summary>
    internal void LeaveChunk()
    {
        Pushed held = _pushed!;
        held.InChunk = false;
        held.Share = ChunkShare.Whole;
    }

    /// <summary>
    /// The columns the scan's consumer reads through functions alone, which a split whose zones give their values takes
    /// from them, per scan like <see cref="Metrics"/>; null for none (<see cref="Scanning.ZoneKeyReads"/>).
    /// </summary>
    internal Scanning.ZoneKeyReads? ZoneKeys { get; set; }

    /// <summary>
    /// What the lane plans of the chunks it reads a part of by their granules (spec C, 2), per lane; null when it reads every
    /// chunk whole.
    /// </summary>
    internal Indexes.GranulePlans? Granules { get; set; }

    /// <summary>What the lane's granule plans work in, kept with the context from one scan to the next.</summary>
    internal Indexes.GranuleScratch GranuleScratch => _granuleScratch ??= new Indexes.GranuleScratch();

    private Indexes.GranuleScratch? _granuleScratch;

    /// <summary>
    /// The small segments of the splits ahead the batch reads along with its own, which a scan over a source whose read is
    /// a round trip gives the batch; made at the first, and held with the context across the scans it serves.
    /// </summary>
    internal AlongSegments? Along { get; set; }

    /// <summary>
    /// The set a batch reads the segments it claimed through while it waits for those another batch of its scan reads
    /// (<see cref="Scanning.ScanSegments.ReadOwnAsync"/>): <see cref="AlongSegments.Own"/>, made at the first such wait.
    /// </summary>
    internal SegmentRequestSet OwnSegments() => (Along ??= new AlongSegments()).Own ??= new SegmentRequestSet { Account = Account };

    /// <summary>
    /// The segments of the splits ahead a batch reads along with its own, and the batch that asks for each; and, for a
    /// context a scan rents to plan them in rather than to run a batch on, the scan's walk over those splits.
    /// </summary>
    /// <remarks>
    /// The lists are blocks of the pool, taken at the first segment and given back once the segments are claimed or
    /// forgotten: a context the scan draws from a pool other scans churn need not have read along before for its batch
    /// to read along without allocating.
    /// </remarks>
    internal sealed class AlongSegments
    {
        private Block<Serialization.Schemas.SegmentSpec> _specs;
        private Block<long> _batches;
        private int _count;

        /// <summary>
        /// The walk of a scan that rented the context to register the segments ahead in; made at the first, and kept with
        /// the context for the next scan that does. One field of the context for both, as a context the pool does not hold,
        /// such as the one that decodes zone maps, is allocated with every field it has.
        /// </summary>
        internal Scanning.AlongWalk? Walk { get; set; }

        /// <summary>
        /// The segments a batch claimed, read while it waits for those another batch of its scan reads; empty between such
        /// waits, and kept here rather than in a field of the context, as <see cref="Walk"/> is.
        /// </summary>
        internal SegmentRequestSet? Own { get; set; }

        internal ReadOnlySpan<Serialization.Schemas.SegmentSpec> Specs => _specs.AsSpan(0, _count);

        /// <summary>The batch that asks for each of <see cref="Specs"/>.</summary>
        internal ReadOnlySpan<long> Batches => _batches.AsSpan(0, _count);

        /// <summary>Adds a segment for the batch to read along, for batch <paramref name="batch"/>.</summary>
        internal void Add(in Serialization.Schemas.SegmentSpec spec, long batch)
        {
            if (_count == Math.Min(_specs.Length, _batches.Length))
            {
                Grow();
            }

            _specs[_count] = spec;
            _batches[_count] = batch;
            _count++;
        }

        /// <summary>Forgets the segments, claimed or none for the next batch, and gives the blocks back.</summary>
        internal void Clear()
        {
            _count = 0;
            Blocks.Return(_specs);
            Blocks.Return(_batches);
            _specs = default;
            _batches = default;
        }

        /// <summary>Takes blocks twice as long, or the first, and moves the segments into them.</summary>
        private void Grow()
        {
            int length = _count == 0 ? 16 : _count * 2;
            Block<Serialization.Schemas.SegmentSpec> specs = Blocks.Rent<Serialization.Schemas.SegmentSpec>(length);
            Block<long> batches = Blocks.Rent<long>(length);
            Specs.CopyTo(specs);
            Batches.CopyTo(batches);
            int count = _count;
            Clear();
            (_specs, _batches, _count) = (specs, batches, count);
        }
    }

    /// <summary>
    /// Replaces the selection and returns what was there, for a reader that re-bases it per child.
    /// </summary>
    /// <param name="rows">The new selection, or the default to clear it.</param>
    /// <param name="count">How many entries of <paramref name="rows"/> are live.</param>
    /// <param name="selectionBase">The row its entries count from (<see cref="SelectionBase"/>).</param>
    /// <returns>The previous selection, to be restored by the caller with <see cref="RestoreSelection"/>.</returns>
    internal SavedSelection ExchangeSelection(Block<int> rows, int count, long selectionBase = 0)
    {
        SavedSelection previous = new SavedSelection(_selection, _selectionCount, _selectionStart, _selectionBase);
        _selection = rows;
        _selectionCount = rows.IsDefault ? 0 : count;
        _selectionStart = -1;
        _selectionBase = rows.IsDefault ? 0 : selectionBase;
        return previous;
    }

    /// <summary>
    /// Replaces the selection with the rows <c>[start, start + count)</c>, which are written into
    /// <paramref name="buffer"/> only if a reader asks for them one by one.
    /// </summary>
    /// <param name="buffer">A buffer of at least <paramref name="count"/> entries, the caller's until it restores the selection.</param>
    /// <param name="start">The first row.</param>
    /// <param name="count">How many rows.</param>
    /// <returns>The previous selection, to be restored by the caller with <see cref="RestoreSelection"/>.</returns>
    internal SavedSelection ExchangeSelectionRange(Block<int> buffer, int start, int count)
    {
        SavedSelection previous = new SavedSelection(_selection, _selectionCount, _selectionStart, _selectionBase);
        _selection = buffer;
        _selectionCount = count;
        _selectionStart = start;
        _selectionBase = 0;
        return previous;
    }

    /// <summary>Puts back a selection an exchange displaced.</summary>
    /// <param name="saved">What the exchange returned.</param>
    internal void RestoreSelection(in SavedSelection saved)
    {
        _selection = saved.Buffer;
        _selectionCount = saved.Count;
        _selectionStart = saved.Start;
        _selectionBase = saved.Base;
    }

    /// <summary>
    /// A selection an exchange displaced: its buffer, its count, its first row while it is a range not yet written out,
    /// and the row its entries count from.
    /// </summary>
    internal readonly struct SavedSelection
    {
        internal SavedSelection(Block<int> buffer, int count, int start, long selectionBase)
        {
            Buffer = buffer;
            Count = count;
            Start = start;
            Base = selectionBase;
        }

        internal Block<int> Buffer { get; }

        internal int Count { get; }

        internal int Start { get; }

        internal long Base { get; }
    }

    /// <summary>The pushed predicate and the projection's fields, held behind one reference rather than inline.</summary>
    /// <remarks>
    /// This context is allocated once per lane of every scan, filtered or not: inline, the fields
    /// would cost every scan in the process to serve the few that push. Behind a reference they
    /// cost eight bytes, and the holder is allocated once for a scan that pushes and reused by each
    /// of its splits; the predicate itself is the scan's, built once.
    /// </remarks>
    private sealed class Pushed
    {
        internal byte[]? Field;
        internal Compute.EncodedPredicate? Predicate;
        internal Compute.PushedVariantKey? Key;
        internal Layouts.FieldMask Fields;
        internal bool FieldsHonoured;
        internal ulong EncodedFields;
        internal Types.Variants.ApartKeys? ApartKeys;
        internal bool FewRowsOfChunks;
        internal ScanReach? Reach;
        internal ChunkShare Share;
        internal bool InChunk;
        internal Types.Variants.TakenVariants? Taken;
        internal Types.Variants.VariantTake? TakeNext;
        internal MemoryReserve? Reserve;
        internal long Raised;
    }

    private Pushed? _pushed;

    /// <summary>
    /// The column whose predicate this pass may let an encoding answer instead of decoding, or
    /// <see langword="null"/> when there is none.
    /// </summary>
    /// <remarks>
    /// Carried here for the selection's reason: <c>LayoutReader.Execute</c> is a public extension
    /// point and the readers are the only place that holds a serialized node and its decoder at the
    /// same time. It names the field rather than resolving it, because which layout child is that
    /// field is the struct reader's business and no one else's.
    /// </remarks>
    internal ReadOnlySpan<byte> PushedField => _pushed?.Field;

    /// <summary>The predicate on <see cref="PushedField"/>: a comparison, a range, a set or a prefix.</summary>
    internal Compute.EncodedPredicate? PushedPredicate => _pushed?.Predicate;

    /// <summary>
    /// The key of the variant column <see cref="PushedField"/> names whose typed column the predicate reads, and the class it
    /// reads it as; null for a predicate on the column itself.
    /// </summary>
    internal Compute.PushedVariantKey? PushedKey => _pushed?.Key;

    /// <summary>Replaces the pushed predicate's variant key and returns what was there, for the driver to restore.</summary>
    internal Compute.PushedVariantKey? ExchangePushedKey(Compute.PushedVariantKey? key)
    {
        if (_pushed is null && key is null)
        {
            return null;
        }

        Pushed held = _pushed ??= new Pushed();
        Compute.PushedVariantKey? previous = held.Key;
        held.Key = key;
        return previous;
    }

    /// <summary>
    /// Whether the reader running right now is inside the column <see cref="PushedField"/> names.
    /// </summary>
    /// <remarks>
    /// Set by the struct reader around the matching child and cleared again after it, so that the
    /// leaf below it knows the node it holds is the predicate's without re-deriving the path. A
    /// reader that executes a child which is not part of the column's values -- a zone map, say --
    /// clears it for that child, or the leaf would answer the predicate over a table of statistics.
    /// </remarks>
    internal bool PredicateAtNode { get; set; }

    /// <summary>
    /// What the pushed predicate became on the codes of the dictionary layout read last: the file's layout and the node,
    /// the predicate it came from, and the codes' predicate, or null where the verdicts are spread over the codes one by
    /// one. Worked out once a context and dictionary from the verdicts on its values, which the scan retains.
    /// </summary>
    internal (Layouts.LayoutTree? Tree, int Layout, Compute.EncodedPredicate? Source, Compute.EncodedPredicate? Codes) DictionaryCodes { get; set; }

    /// <summary>
    /// Whether an encoding answered <see cref="PushedField"/>'s comparison during this pass.
    /// </summary>
    /// <remarks>
    /// The driver reads it to know which of the two shapes the pass produced, and it is the
    /// encoding's own answer rather than a guess: a column can only be asked once its blob is
    /// parsed, which happens inside the reader and not where the pass is decided.
    /// </remarks>
    internal bool PredicateAnswered { get; set; }

    /// <summary>
    /// The projection a struct decode may honour itself, instead of decoding every field and
    /// narrowing afterwards.
    /// </summary>
    /// <remarks>
    /// A struct layout reads only the fields a projection names. A struct stored as one array node
    /// has no layout to do that, so without this the whole of it is decoded and all but one column
    /// thrown away, which on a wide file costs slightly more than not projecting at all. It rides
    /// on the holder the pushed comparison already allocates, so a scan that projects nothing pays
    /// nothing for it.
    /// </remarks>
    internal Layouts.FieldMask PushedFields =>
        _pushed is null ? Layouts.FieldMask.All : _pushed.Fields;

    /// <summary>Whether a struct decode consumed <see cref="PushedFields"/> and narrowed itself.</summary>
    internal bool FieldsHonoured
    {
        get => _pushed is not null && _pushed.FieldsHonoured;
        set => (_pushed ??= new Pushed()).FieldsHonoured = value;
    }

    /// <summary>Replaces the pushed projection and returns what was there, for the caller to restore.</summary>
    /// <param name="fields">The projection, or <see cref="Layouts.FieldMask.All"/> to clear it.</param>
    /// <returns>The previous projection.</returns>
    internal Layouts.FieldMask ExchangePushedFields(Layouts.FieldMask fields)
    {
        Pushed held = _pushed ??= new Pushed();
        Layouts.FieldMask previous = held.Fields;
        held.Fields = fields;
        return previous;
    }

    /// <summary>
    /// The fields of the next struct decoded, a bit each below 64, whose own nodes may stay a dictionary or run-end
    /// node rather than be decoded to canonical form, as <see cref="KeepEncodings"/> lets a column's: those its
    /// consumer reads encoded. A struct stored as one array node has no column of its own a layout reader grants,
    /// so a table's keys came out canonical, their values gathered at every row for a group by that reads codes.
    /// Taken and cleared by the struct, as its projection is; none by default.
    /// </summary>
    internal ulong EncodedFields => _pushed?.EncodedFields ?? 0;

    /// <summary>Replaces <see cref="EncodedFields"/> and returns what was there, for the caller to restore.</summary>
    /// <param name="fields">The fields, a bit each; 0 to clear them.</param>
    /// <returns>The previous fields.</returns>
    internal ulong ExchangeEncodedFields(ulong fields)
    {
        if (_pushed is null && fields == 0)
        {
            return 0;
        }

        Pushed held = _pushed ??= new Pushed();
        ulong previous = held.EncodedFields;
        held.EncodedFields = fields;
        return previous;
    }

    /// <summary>
    /// Replaces the pushed predicate and returns what was there, for the driver to restore.
    /// </summary>
    /// <param name="field">The field's name, UTF-8, or <see langword="null"/> to clear it.</param>
    /// <param name="predicate">The predicate on it.</param>
    /// <returns>The previous predicate.</returns>
    internal (byte[]? Field, Compute.EncodedPredicate? Predicate) ExchangePushedPredicate(
        byte[]? field, Compute.EncodedPredicate? predicate)
    {
        Pushed held = _pushed ??= new Pushed();
        (byte[]? Field, Compute.EncodedPredicate? Predicate) previous = (held.Field, held.Predicate);
        held.Field = field;
        held.Predicate = predicate;
        return previous;
    }

    /// <summary>
    /// Decoded chunks held across the batches carved out of them. Never cleared by
    /// <see cref="ResetBatch"/>; that is the whole point.
    /// </summary>
    /// <remarks>
    /// The context's own unless a scan <see cref="ShareRetained"/>s one table between every context
    /// it runs -- its lanes and its key source -- so that a chunk is decoded once per scan rather
    /// than once per context that meets it. Created at the first claim: a file whose chunk is its
    /// batch never retains anything, and the scan paths hold tight allocation ceilings.
    /// </remarks>
    private RetainedChunks? _retained;

    /// <summary>Whether this context owns <see cref="_retained"/>, and so advances its floor and disposes it.</summary>
    private bool _ownsRetained = true;

    /// <summary>The claim this context holds on a chunk it has not decoded yet, or null.</summary>
    private RetainedChunk? _claim;

    /// <summary>
    /// The number of the batch in flight, in the order the scan walks its rows. A retained chunk
    /// records the last batch that borrowed it, and is evicted only once the scan has moved past it.
    /// </summary>
    /// <remarks>
    /// Set by the scan that drives this context, per split; a context running alone counts its own
    /// batches through <see cref="ResetBatch"/>.
    /// </remarks>
    internal long Batch { get; set; }

    /// <summary>
    /// How many rows of the batch in flight's window precede it, when the scan grouped its batches
    /// into windows; see <see cref="WindowSpan"/>.
    /// </summary>
    internal int WindowLead { get; set; }

    /// <summary>
    /// How many rows the batch in flight's window holds, or zero when the scan driving this context
    /// did not group its batches: a flat reader decodes a chunk larger than a batch one window at
    /// a time, and a chunk whole when no window was given.
    /// </summary>
    /// <remarks>
    /// In the batch's row space: a reader that runs a child over the batch's rows translated, as a
    /// chunked one does, leaves it as it is, and a window a reader finds under its start row is used
    /// only when it holds the rows asked for, so a child read in another row space is never handed
    /// another window's rows.
    /// </remarks>
    internal int WindowSpan { get; set; }

    /// <summary>
    /// What the decodes of the batch in flight have produced, or stand for, in 64-byte units: the
    /// most the arena rounds an allocation up to, which lets an <see cref="int"/> count 128 GiB.
    /// </summary>
    internal int BatchDecoded { get; set; }

    /// <summary>The table of retained chunks, created at the first claim; a context running alone reads a few columns.</summary>
    private RetainedChunks Retained => _retained ??= RetainedChunks.Create(columns: 3, lanes: 1);

    /// <summary>The retained decode for <paramref name="key"/>, if one is published; no claim is made.</summary>
    /// <param name="key">From <see cref="SegmentKey"/>, <see cref="LayoutKey"/> or <see cref="ChildKey"/>.</param>
    /// <param name="arena">The arena holding it. The caller may borrow from this until eviction.</param>
    /// <param name="nodeIndex">The node's index in <paramref name="arena"/>.</param>
    /// <returns><see langword="true"/> when this key is retained.</returns>
    /// <remarks>
    /// For a reader that decides only after a look at the node whether it decodes the chunk at all:
    /// a claim made and given back on every batch of a chunk the encoding serves without a decode
    /// would be an entry churned per batch.
    /// </remarks>
    internal bool TryPeekRetained(long key, out CanonicalArena arena, out int nodeIndex)
    {
        if (_retained is not null)
        {
            return _retained.Peek(key, Batch, out arena, out nodeIndex);
        }

        arena = null!;
        nodeIndex = -1;
        return false;
    }

    /// <summary>
    /// Whether contexts of this context's scan decode beside it into the table it retains into,
    /// and the table holds a decode: whether a chunk this context reads may be one another context
    /// is decoding.
    /// </summary>
    internal bool MeetsOtherLanes => !_ownsRetained && _retained is { Contended: true };

    /// <summary>
    /// Makes this context retain into <paramref name="shared"/>, a table another context of the same
    /// scan may retain into too. The scan that shares it advances its floor and disposes it.
    /// </summary>
    /// <param name="shared">The scan's table.</param>
    internal void ShareRetained(RetainedChunks shared)
    {
        ArgumentNullException.ThrowIfNull(shared);
        if (_retained is not null)
        {
            throw new InvalidOperationException("This scan context already retains chunks of its own.");
        }

        _retained = shared;
        _ownsRetained = false;
    }

    /// <summary>
    /// Makes this context retain into <paramref name="shared"/>, a table it holds a share of, given back as it is disposed:
    /// the last share disposes the table.
    /// </summary>
    /// <param name="shared">The table.</param>
    internal void HoldShare(RetainedChunks.Shared shared)
    {
        ArgumentNullException.ThrowIfNull(shared);
        if (_retained is not null)
        {
            throw new InvalidOperationException("This scan context already retains chunks of its own.");
        }

        _retained = shared;
        _ownsRetained = true;
    }

    /// <summary>
    /// The retention key for a flat layout, which its segment identifies within the file.
    /// </summary>
    /// <param name="segmentId">The segment.</param>
    internal static long SegmentKey(uint segmentId) => segmentId;

    /// <summary>
    /// How many validated nodes are remembered at once. One per column that carries a side table
    /// needing an O(n) check, which the schema bounds; past it, nodes are simply re-checked.
    /// </summary>
    private const int CheckedNodeSlots = 8;

    /// <summary>
    /// What this context remembers of the file's bytes from one batch to the next: the nodes whose
    /// O(n) validation has already passed, and the blobs it keeps parsed; and the arena a decode
    /// builds a slice of its rows in. Null until a reader opens a node-check scope, a blob is kept or
    /// a decode slices.
    /// </summary>
    /// <remarks>
    /// One field, and allocated on first use, because the scan paths hold tight allocation
    /// ceilings. An inline array of keys, a count and a nullable segment id would be three struct
    /// fields on every <see cref="ScanContext"/> whether or not a scan ever opens a scope, and
    /// moving one of them to <c>ArrayDecodeContext</c> only shifts the cost onto a smaller object.
    /// As one reference, allocated only when a reader opens a scope -- which only a take on a node
    /// bigger than its batch, or a batch decoding its own rows of one, does -- or when a context
    /// of the scans' pool keeps a blob, a context that reads metadata pays nothing at all.
    /// </remarks>
    private BatchMemory? _memory;

    /// <summary>The segment whose blob is being decoded, while a node-check scope is open.</summary>
    internal uint? NodeCheckScope =>
        _memory is { } memory && memory.Checks[0] != 0 ? (uint)(memory.Checks[0] - 1) : null;

    /// <summary>Opens a node-check scope. See <see cref="ArrayDecodeContext.IsNodeChecked"/>.</summary>
    /// <param name="segmentId">The segment whose blob is being decoded.</param>
    /// <returns>What was in force, for <see cref="EndNodeCheckScope"/>.</returns>
    internal uint? BeginNodeCheckScope(uint segmentId)
    {
        uint? previous = NodeCheckScope;
        (_memory ??= new BatchMemory()).Checks[0] = (long)segmentId + 1;
        return previous;
    }

    /// <summary>Restores what <see cref="BeginNodeCheckScope"/> displaced.</summary>
    /// <param name="previous">Its return value.</param>
    internal void EndNodeCheckScope(uint? previous)
    {
        if (_memory is { } memory)
        {
            memory.Checks[0] = previous is uint segment ? (long)segment + 1 : 0;
        }
    }

    /// <summary>
    /// Whether a per-node validation walk has already been run and passed during this scan.
    /// </summary>
    /// <param name="key">From <see cref="NodeCheckKey"/>.</param>
    /// <returns><see langword="true"/> when the walk may be skipped.</returns>
    /// <remarks>
    /// <para>
    /// What is remembered is a verdict, not a result, and that is the whole point. `vortex.runend`
    /// checks that its run ends ascend and `Patches` checks that its indices do -- O(side table)
    /// walks over bytes that belong to the node, not to the batch. `FlatLayoutReader` serves a take
    /// one batch at a time, so without this the same walk runs again for every batch and dominates
    /// a selective take.
    /// </para>
    /// <para>
    /// Caching the decode instead would cost a retained <see cref="CanonicalArena"/> per entry,
    /// which the scan paths' allocation ceilings do not leave room for. A verdict is one long in a
    /// small array allocated the first time a reader opens a scope, so a scan that never opens one
    /// allocates nothing for it.
    /// </para>
    /// <para>
    /// Never cleared by <see cref="ResetBatch"/>, and it must not be: the fact it records is about
    /// the file's bytes, which do not change between batches. Overflow is not an error and not a
    /// correctness problem -- past <see cref="CheckedNodeSlots"/> entries a node is simply
    /// re-checked.
    /// </para>
    /// </remarks>
    internal bool IsNodeChecked(long key)
    {
        if (_memory is not { } memory)
        {
            return false;
        }

        long stored = key + 1;
        for (int i = 1; i <= CheckedNodeSlots; i++)
        {
            long slot = memory.Checks[i];
            if (slot == stored)
            {
                return true;
            }

            if (slot == 0)
            {
                return false;
            }
        }

        return memory.More?.IsChecked(stored) == true;
    }

    /// <summary>Records that the walk named by <paramref name="key"/> ran and passed.</summary>
    /// <param name="key">From <see cref="NodeCheckKey"/>.</param>
    /// <remarks>
    /// Past <see cref="CheckedNodeSlots"/> entries a node is simply re-checked: this may only ever
    /// save work, never skip a check that has not passed.
    /// </remarks>
    internal void MarkNodeChecked(long key)
    {
        if (_memory is not { } memory)
        {
            return;
        }

        for (int i = 1; i <= CheckedNodeSlots; i++)
        {
            if (memory.Checks[i] == 0)
            {
                memory.Checks[i] = key + 1;
                return;
            }
        }

        (memory.More ??= new NodeFacts()).MarkChecked(key + 1);
    }

    /// <summary>
    /// The valid rows before <paramref name="start"/> this context last counted in the node named by
    /// <paramref name="key"/>, when it counted any there.
    /// </summary>
    /// <param name="key">From <see cref="NodeCheckKey"/>.</param>
    /// <param name="start">The row the count stops at.</param>
    /// <param name="count">The valid rows before it.</param>
    internal bool TryValidBefore(long key, out int start, out int count)
    {
        if (_memory is { } memory && memory.RankKey == key + 1)
        {
            start = memory.RankStart;
            count = memory.RankCount;
            return true;
        }

        if (_memory?.More is { } more && more.TryRank(key + 1, out start, out count))
        {
            return true;
        }

        start = 0;
        count = 0;
        return false;
    }

    /// <summary>
    /// Records that <paramref name="count"/> rows before <paramref name="start"/> are valid in the
    /// node named by <paramref name="key"/>, for the next range of it this context reads.
    /// </summary>
    /// <param name="key">From <see cref="NodeCheckKey"/>.</param>
    /// <param name="start">The row the count stops at.</param>
    /// <param name="count">The valid rows before it.</param>
    internal void RememberValidBefore(long key, int start, int count)
    {
        if (_memory is { } memory)
        {
            // The one count read first is the last node's; another node's, which a batch of many
            // columns each spanning many batches leaves behind, is kept with the other facts.
            if (memory.RankKey != 0 && memory.RankKey != key + 1)
            {
                (memory.More ??= new NodeFacts()).Remember(memory.RankKey, memory.RankStart, memory.RankCount);
            }

            memory.RankKey = key + 1;
            memory.RankStart = start;
            memory.RankCount = count;
        }
    }

    /// <summary>
    /// How many tables derived from nodes a context keeps (<see cref="KeepNodeTable"/>): one per column read a range at a
    /// time whose encoding builds one, as a batch of a few text columns does; past it, the oldest is let go and rebuilt
    /// when its node is read again.
    /// </summary>
    private const int NodeTableSlots = 4;

    /// <summary>
    /// The table a decoder built from the node named by <paramref name="key"/> and kept with
    /// <see cref="KeepNodeTable"/>, when it is kept under the same <paramref name="tag"/>.
    /// </summary>
    /// <param name="key">From <see cref="NodeCheckKey"/>.</param>
    /// <param name="tag">What the table was built against, which must match: the decoder's own check.</param>
    /// <param name="table">The table's block, the context's.</param>
    /// <param name="facts">What the decoder kept with it.</param>
    internal bool TryNodeTable(long key, long tag, out Block<long> table, out long facts)
    {
        if (_memory?.Tables is { } tables)
        {
            foreach (ref readonly NodeTable kept in tables.AsSpan())
            {
                if (kept.Key == key + 1 && kept.Tag == tag)
                {
                    (table, facts) = (kept.Table, kept.Facts);
                    return true;
                }
            }
        }

        (table, facts) = (default, 0);
        return false;
    }

    /// <summary>
    /// Keeps <paramref name="table"/>, a block of the pool built from the node named by <paramref name="key"/>, for the next
    /// ranges of that node this context reads, until the context is recycled.
    /// </summary>
    /// <param name="key">From <see cref="NodeCheckKey"/>.</param>
    /// <param name="tag">What the table was built against.</param>
    /// <param name="facts">What the decoder keeps with it.</param>
    /// <param name="table">The table, which the context then owns and gives back to the pool.</param>
    /// <remarks>
    /// Like a passed check, a table is a fact of the file's bytes, not of the batch, and the reader only names a node
    /// within a scan: <see cref="Recycle"/> gives every table back, so none outlives the scan that read its node. A
    /// kernel that reads through a kept table still bounds what it reads by the table, never by the bytes again.
    /// </remarks>
    internal void KeepNodeTable(long key, long tag, long facts, Block<long> table)
    {
        BatchMemory memory = _memory ??= new BatchMemory();
        NodeTable[] tables = memory.Tables ??= new NodeTable[NodeTableSlots];
        ref NodeTable slot = ref tables[memory.NextTable];
        memory.NextTable = (memory.NextTable + 1) % NodeTableSlots;
        Blocks.Return(slot.Table);
        slot = new NodeTable(key + 1, tag, facts, table);
    }

    /// <summary>Gives every kept table back to the pool.</summary>
    private void ForgetNodeTables()
    {
        if (_memory?.Tables is { } tables)
        {
            foreach (ref NodeTable kept in tables.AsSpan())
            {
                Blocks.Return(kept.Table);
                kept = default;
            }

            _memory.NextTable = 0;
        }
    }

    /// <summary>A table a decoder built from a node: its key plus one (0: empty), its tag, its facts and its entries.</summary>
    private readonly record struct NodeTable(long Key, long Tag, long Facts, Block<long> Table);

    /// <summary>See <see cref="_memory"/>.</summary>
    private sealed class BatchMemory
    {
        /// <summary>The tables decoders kept (<see cref="KeepNodeTable"/>), made at the first.</summary>
        internal NodeTable[]? Tables;

        /// <summary>The slot the next table kept takes.</summary>
        internal int NextTable;

        /// <summary>
        /// The open scope in slot 0 and the passed checks in slots 1 and up, each stored as its value
        /// plus one so that 0 means empty.
        /// </summary>
        internal CheckSlots Checks;

        /// <summary>The blobs kept parsed, made at the first one a context of the scans' pool keeps.</summary>
        internal KeptBlobs? Blobs;

        /// <summary>
        /// The node whose valid rows were last counted, stored as its key plus one, the row the count
        /// stops at and the count: a context reads the ranges of a node in ascending order, and the
        /// next count starts from this one rather than from the node's first row.
        /// </summary>
        internal long RankKey;

        internal int RankStart;

        internal int RankCount;

        /// <summary>
        /// The checks and counts past what the slots and the one count hold, made at the first that
        /// overflows them: a batch of a wide table whose columns each span many batches, as the
        /// reference writes them a megabyte of each, visits more nodes than the slots remember, and
        /// would otherwise walk each of them again at every batch.
        /// </summary>
        internal NodeFacts? More;

        /// <summary>The arena a decode builds a slice of its rows in (<see cref="BeginSlice"/>), made on the first.</summary>
        internal CanonicalArena? Slice;

        /// <summary>Whether a decode builds a slice of its rows, and the retained decode that was in flight when it began.</summary>
        internal bool Slicing;

        internal RetainedChunk? SliceBuilding;
    }

    /// <summary>
    /// What a context remembers of more nodes than <see cref="BatchMemory"/>'s slots: per node key,
    /// whether its O(n) checks passed and its last valid count, in an open-addressed table of a fixed
    /// size; past three quarters of it, a node is simply checked and counted again.
    /// </summary>
    private sealed class NodeFacts
    {
        private const int Capacity = 512;
        private const int MostEntries = Capacity * 3 / 4;

        // Each node's key plus one, so that 0 is an empty entry.
        private readonly long[] _keys = new long[Capacity];
        private readonly bool[] _checked = new bool[Capacity];
        private readonly int[] _rankStart = new int[Capacity];
        private readonly int[] _rankCount = new int[Capacity];
        private int _count;

        internal bool IsChecked(long stored) => Find(stored, add: false) is int at and >= 0 && _checked[at];

        internal void MarkChecked(long stored)
        {
            int at = Find(stored, add: true);
            if (at >= 0)
            {
                _checked[at] = true;
            }
        }

        internal bool TryRank(long stored, out int start, out int count)
        {
            int at = Find(stored, add: false);
            if (at >= 0 && _rankStart[at] >= 0)
            {
                start = _rankStart[at];
                count = _rankCount[at];
                return true;
            }

            start = 0;
            count = 0;
            return false;
        }

        internal void Remember(long stored, int start, int count)
        {
            int at = Find(stored, add: true);
            if (at >= 0)
            {
                _rankStart[at] = start;
                _rankCount[at] = count;
            }
        }

        internal void Clear()
        {
            if (_count == 0)
            {
                return;
            }

            Array.Clear(_keys);
            Array.Clear(_checked);
            _count = 0;
        }

        private int Find(long stored, bool add)
        {
            int at = (int)((ulong)stored * 0x9E3779B97F4A7C15UL >> 55);
            for (int probe = 0; probe < Capacity; probe++)
            {
                long key = _keys[at];
                if (key == stored)
                {
                    return at;
                }

                if (key == 0)
                {
                    if (!add || _count >= MostEntries)
                    {
                        return -1;
                    }

                    _keys[at] = stored;
                    _rankStart[at] = -1;
                    _count++;
                    return at;
                }

                at = (at + 1) & (Capacity - 1);
            }

            return -1;
        }
    }

    [InlineArray(CheckedNodeSlots + 1)]
    private struct CheckSlots
    {
        private long _slot;
    }

    /// <summary>
    /// Names one serialized node of one segment's array blob, or <see langword="null"/> when the
    /// pair cannot be named without collision.
    /// </summary>
    /// <remarks>
    /// A node index is stable across batches, which is what makes this a key rather than a guess:
    /// <c>ArrayBlobReader.LoadCore</c> resets the node arena before every parse, so the arena holds
    /// one blob at a time and a node's index is a deterministic function of that blob's bytes. Parse
    /// the same segment in any batch, next to any other column, and the same node lands at the same
    /// index. The null return is a proof rather than a hope: 31 bits each is far above any real
    /// file, and one that exceeded it would re-check rather than confuse two nodes.
    /// </remarks>
    /// <param name="segmentId">The segment whose blob was parsed.</param>
    /// <param name="nodeIndex">The node's index in the node arena.</param>
    internal static long? NodeCheckKey(uint segmentId, int nodeIndex) =>
        segmentId < (1u << 31) && nodeIndex >= 0
            ? ((long)segmentId << 31) | (uint)nodeIndex
            : null;

    /// <summary>
    /// The retention key for a whole layout node, which its index identifies within the tree.
    /// </summary>
    /// <remarks>
    /// A second namespace above the segment ids rather than a second cache: the eviction rule is
    /// the load-bearing part of this mechanism and there should be exactly one of it. A dict
    /// layout's values child and a list layout's elements child are re-requested whole on every
    /// batch, so they need the same "decoded once, borrowed by many batches" treatment a chunk
    /// larger than a batch needs -- but they are named by a position in the layout tree, not by a
    /// segment.
    /// </remarks>
    /// <param name="layoutNodeIndex">The node's index in the layout tree.</param>
    internal static long LayoutKey(int layoutNodeIndex) => (1L << 32) | (uint)layoutNodeIndex;

    /// <summary>
    /// The retention key for the window of a flat layout's chunk that starts at row
    /// <paramref name="windowStart"/>; <see langword="null"/> when the pair cannot be named.
    /// </summary>
    /// <remarks>
    /// A namespace of its own under bit 60, apart from the whole chunk under the bare segment id
    /// and from the shared children under bit 62: a chunk decoded whole and a window of the same
    /// chunk are different entries with different lifetimes, and a lookup that confused them would
    /// hand a batch a node of the wrong length. The key names where a window starts and not how long
    /// it is, so a reader that finds one checks that it holds its rows before it slices.
    /// </remarks>
    /// <param name="segmentId">The chunk's segment.</param>
    /// <param name="windowStart">The window's first row, in the chunk's space.</param>
    internal static long? WindowKey(uint segmentId, int windowStart) =>
        segmentId < (1u << 29) && windowStart >= 0
            ? (1L << 60) | ((long)segmentId << 31) | (uint)windowStart
            : null;

    /// <summary>
    /// The retention key for one serialized array node inside a segment's blob, or
    /// <see langword="null"/> when the pair cannot be named without collision.
    /// </summary>
    /// <remarks>
    /// A third namespace, above the two below 2^33, for the children an <em>array</em> encoding
    /// shares between batches rather than the ones a <em>layout</em> does. A dictionary stored as
    /// one array node has no layout to hold its values child, so its key is the pair
    /// <c>(segment, node)</c> -- the same pair <see cref="NodeCheckKey"/> names, and stable for the
    /// same reason: the node arena holds one blob at a time, so a node's index is a function of
    /// that blob's bytes.
    /// </remarks>
    /// <param name="segmentId">The segment whose blob was parsed.</param>
    /// <param name="nodeIndex">The node's index in the node arena.</param>
    internal static long? ChildKey(uint segmentId, int nodeIndex) =>
        segmentId < (1u << 31) && nodeIndex >= 0
            ? (1L << 62) | ((long)segmentId << 31) | (uint)nodeIndex
            : null;

    /// <summary>Whether a retained decode is already in flight, so another may not be opened.</summary>
    internal bool IsRetaining => _building is not null;

    /// <summary>
    /// Whether the retained decode in flight may retain a child of its node one level down: it is
    /// not itself such a child, whose own children are decoded in place.
    /// </summary>
    internal bool CanRetainChild => _building is not null && _child is null;

    /// <summary>
    /// The retained child under <paramref name="key"/>, lent to the entry being decoded, when one is
    /// published; otherwise a claim on it, which the caller closes with
    /// <see cref="BeginRetainedChildDecode"/> and <see cref="EndRetainedChildDecode"/>.
    /// </summary>
    /// <param name="key">From <see cref="ChildKey"/>.</param>
    /// <param name="arena">The arena holding the child.</param>
    /// <param name="nodeIndex">The child's node in <paramref name="arena"/>.</param>
    /// <returns><see langword="true"/> when the child is retained.</returns>
    /// <remarks>
    /// Another context decoding the same child at that moment is not waited for: this one decodes
    /// the child too, into an entry of its own (see <see cref="RetainedChunks"/>).
    /// </remarks>
    /// <exception cref="InvalidOperationException">No retained decode is in flight, or a child's is.</exception>
    internal bool TryGetRetainedChild(long key, out CanonicalArena arena, out int nodeIndex)
    {
        if (!CanRetainChild)
        {
            throw new InvalidOperationException(
                "A child is retained under an entry being decoded, and never under another child.");
        }

        AbandonRetainedChild();
        if (_retained!.TryGetFor(key, this, Batch, _building!, out RetainedChunk? claim, out arena, out nodeIndex))
        {
            return true;
        }

        _childClaim = claim;
        return false;
    }

    /// <summary>Redirects <see cref="Canonical"/> at the arena of the child this context has claimed.</summary>
    /// <returns>The arena, which the caller must close with <see cref="EndRetainedChildDecode"/>.</returns>
    /// <exception cref="InvalidOperationException">No child is claimed.</exception>
    internal CanonicalArena BeginRetainedChildDecode()
    {
        RetainedChunk claim = _childClaim ?? throw new InvalidOperationException(
            "No child is claimed on this scan context: a child's decode follows a miss of TryGetRetainedChild.");
        _childClaim = null;
        _child = claim;
        CanonicalArena arena = claim.Arena ??= new RetainingArena(Account);
        arena.Account = Account;
        claim.Depend(Segments.OwnerHolding(Nodes.FirstBlobBuffer()));
        return arena;
    }

    /// <summary>
    /// Ends the child's redirect and publishes it, lent to the entry being decoded, or discards it
    /// when its decode failed.
    /// </summary>
    /// <param name="nodeIndex">The decoded child's index in its arena, or -1.</param>
    internal void EndRetainedChildDecode(int nodeIndex)
    {
        RetainedChunk? entry = _child;
        _child = null;
        if (entry is null)
        {
            return;
        }

        if (nodeIndex < 0)
        {
            _retained!.Abandon(entry);
            return;
        }

        _retained!.PublishFor(entry, nodeIndex, Batch, _building!);
    }

    private void AbandonRetainedChild()
    {
        if (_childClaim is { } claim)
        {
            _childClaim = null;
            _retained!.Abandon(claim);
        }
    }

    /// <summary>
    /// Records that a layout reader loaded <paramref name="owner"/>'s segment into the node arena
    /// while a retained decode runs, so the entry keeps that segment alive.
    /// </summary>
    /// <param name="owner">The owner, held by the batch's request set; no reference taken.</param>
    internal void NoteSegment(SegmentOwner owner) => (_child ?? _building)?.Depend(owner);

    /// <summary>
    /// The retained decode for <paramref name="key"/>, if one is held; otherwise a claim on the key,
    /// which the caller closes with <see cref="BeginRetainedDecode"/> and
    /// <see cref="EndRetainedDecode"/>, or gives up with <see cref="AbandonRetained"/>.
    /// </summary>
    /// <param name="key">From <see cref="SegmentKey"/>, <see cref="LayoutKey"/> or <see cref="ChildKey"/>.</param>
    /// <param name="arena">The arena holding it. The caller may borrow from this until eviction.</param>
    /// <param name="nodeIndex">The node's index in <paramref name="arena"/>.</param>
    /// <returns><see langword="true"/> when this key is retained.</returns>
    /// <remarks>
    /// Touching an entry is what keeps it from eviction while the batch in flight borrows it, so it
    /// happens on the hit path and not only when the entry is created. A miss claims the key: when
    /// another context of the scan is decoding it at that moment, the claim is on an entry of this
    /// context's own, which it decodes too rather than wait (<see cref="RetainedChunks"/>); a chunk
    /// is otherwise decoded once per scan. A claim still held from an earlier miss is given up
    /// first, since this context has moved on without decoding it; inside a retained decode the
    /// table is only looked at, never claimed, because the context already holds one claim.
    /// </remarks>
    internal bool TryGetRetained(long key, out CanonicalArena arena, out int nodeIndex)
    {
        if (_building is not null)
        {
            if (_retained is not null)
            {
                return _retained.Peek(key, Batch, out arena, out nodeIndex);
            }

            arena = null!;
            nodeIndex = -1;
            return false;
        }

        AbandonRetained();
        if (Retained.TryGet(key, this, Batch, out RetainedChunk? claim, out arena, out nodeIndex))
        {
            return true;
        }

        _claim = claim;
        return false;
    }

    /// <summary>Gives up the claim a miss of <see cref="TryGetRetained"/> made, for a path that decodes nothing under it.</summary>
    internal void AbandonRetained()
    {
        AbandonRetainedChild();
        if (_claim is { } claim)
        {
            _claim = null;
            _retained!.Abandon(claim);
        }
    }

    /// <summary>
    /// Redirects <see cref="Canonical"/> at the arena of the chunk this context has claimed, so the
    /// decode lands there instead of being copied there afterwards.
    /// </summary>
    /// <returns>The arena, which the caller must close with <see cref="EndRetainedDecode"/>.</returns>
    /// <remarks>
    /// <para>
    /// Decoding straight into the destination is what keeps a large chunk from being walked twice:
    /// decoding into the batch's arena and then deep-copying every buffer into an arena that
    /// outlives the batch is a second full pass over the whole chunk. Nothing about the lifetime
    /// argument changes, because the arena was always the retained one.
    /// </para>
    /// <para>
    /// Each entry owns its own arena, and there is an entry per key rather than a single slot,
    /// because <b>a batch reads several columns, so several flat nodes, each with its own
    /// segment</b>. One slot would let one column evict another mid-batch; one shared arena would
    /// make evicting anything free everything, since <see cref="CanonicalArena.Reset"/> returns
    /// every block it owns. The working set is therefore one chunk per column, which the schema
    /// bounds, and the eviction rule is <see cref="RetainedChunks"/>'s.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">A retained decode is in flight, or no chunk is claimed.</exception>
    internal CanonicalArena BeginRetainedDecode()
    {
        if (_building is not null)
        {
            // A flat layout is a leaf: its decode never re-enters Execute, so a nested redirect
            // would mean the reader tree changed shape under an assumption this method makes.
            throw new InvalidOperationException(
                "A retained decode is already in flight on this scan context.");
        }

        RetainedChunk claim = _claim ?? throw new InvalidOperationException(
            "No chunk is claimed on this scan context: a retained decode follows a miss of TryGetRetained.");
        _building = claim;

        // The arena is made for the first decode the entry holds, not for the claim: a claim given
        // back without a decode, an answer an encoding declined, never needs one. An entry kept from another scan counts
        // for this one from now on.
        CanonicalArena arena = claim.Arena ??= new RetainingArena(Account);
        arena.Account = Account;

        // What the decode views is the blob in the node arena, which a flat reader loads just
        // before it begins; a child decoded inside the redirect notes its own segment as it loads.
        claim.Depend(Segments.OwnerHolding(Nodes.FirstBlobBuffer()));
        return arena;
    }

    /// <summary>
    /// Ends the redirect and publishes the decoded node under the claimed key, or discards the
    /// arena when the decode failed.
    /// </summary>
    /// <param name="nodeIndex">The decoded node's index in the redirected arena, or -1.</param>
    /// <remarks>
    /// Called from a <c>finally</c>, so it has to be correct for the throwing path too: a decode
    /// that raised leaves an arena full of half-built records, which is reset and returned to the
    /// spares rather than published.
    /// </remarks>
    internal void EndRetainedDecode(int nodeIndex)
    {
        RetainedChunk? entry = _building;
        _building = null;
        _claim = null;
        if (entry is null)
        {
            return;
        }

        if (nodeIndex < 0)
        {
            // Nothing was retained on the gathered segments yet, so there is nothing to release.
            _retained!.Abandon(entry);
            return;
        }

        _retained!.Publish(entry, nodeIndex, Batch);
    }

    /// <summary>
    /// Redirects <see cref="Canonical"/> at an arena of this context's own, for a decode that builds
    /// its rows a slice at a time and throws away, once a slice is written, what it built for it:
    /// <see cref="NextSlice"/> clears the arena between slices and <see cref="EndSlice"/> ends the
    /// redirect. A retained decode begun inside it takes the redirect over until it ends, as it does
    /// from the batch's arena.
    /// </summary>
    /// <returns>
    /// False when a slice is already being built, or a retained child is being decoded, in whose
    /// arena the decode then builds its rows whole.
    /// </returns>
    internal bool BeginSlice()
    {
        BatchMemory memory = _memory ??= new BatchMemory();
        if (memory.Slicing || _child is not null)
        {
            return false;
        }

        memory.Slice ??= new CanonicalArena(64, Account);
        memory.SliceBuilding = _building;
        memory.Slicing = true;
        return true;
    }

    /// <summary>Clears the arena of the slice just written, its blocks kept idle for the next slice's.</summary>
    internal void NextSlice() => _memory!.Slice!.ResetKeepingBlocks();

    /// <summary>
    /// Ends the redirect <see cref="BeginSlice"/> made, its arena's blocks given back to the pool: the inputs of a merge each
    /// scan in a context of their own and decode in turn, and blocks each kept for its next decode would be a slice's
    /// columns for each of them, where the pool keeps them for whichever decodes next.
    /// </summary>
    internal void EndSlice()
    {
        BatchMemory memory = _memory!;
        memory.Slicing = false;
        memory.SliceBuilding = null;
        memory.Slice!.Reset();
    }

    /// <summary>
    /// Releases every segment held for the previous batch and resets every arena but those holding
    /// flat layouts' blobs, which the next batch finds parsed when it holds the same bytes.
    /// </summary>
    /// <remarks>
    /// The order is fixed: release segments, then the node arena, then the canonical arena. A
    /// canonical node holds non-owning views into segment memory, so resetting the arenas first
    /// would leave a window in which a live view names released pages. A kept blob's views are read
    /// again only once a batch holds their bytes at the address they name.
    /// </remarks>
    public void ResetBatch()
    {
        // Before anything else: the batch that was borrowing retained arenas is now dead. A context
        // that counts its own batches evicts what the batch before the dead one was the last to
        // borrow -- the dead one touched nothing of it, so no later batch will -- and a context a
        // scan drives leaves the floor to the scan, whose other contexts may still borrow.
        Batch++;
        AbandonRetained();
        if (_ownsRetained)
        {
            _retained?.Release(Batch - 1);
        }

        _selection = default;
        _selectionCount = 0;
        _selectionStart = -1;
        if (_pushed is not null)
        {
            _pushed.Field = null;
            _pushed.Fields = Layouts.FieldMask.All;
            _pushed.EncodedFields = 0;

            // FieldsHonoured is NOT cleared here, and that is the point: a scan has one projection
            // from beginning to end, so whether the struct decodes take it is a fact about the
            // scan. The retained chunks outlive the batch and are narrowed once; a flag that reset
            // per batch would make the second batch narrow an already-narrowed node.
        }

        PredicateAtNode = false;
        PredicateAnswered = false;
        WindowLead = 0;
        WindowSpan = 0;
        BatchDecoded = 0;
        Segments.Release();
        _scratchNodes.Reset();
        _memory?.Blobs?.NextBatch();
        _batchCanonical.ResetKeepingBlocks();
        Scalars.Clear();
        Decode.ResetBatch();
    }

    /// <summary>
    /// Readies a context a scan gave back for a scan of <paramref name="file"/>: the file's
    /// encoding table and read options, and the dtype arena the last scans derived into (<see cref="Types"/>).
    /// </summary>
    /// <remarks>
    /// The node and canonical arenas, the scalars, the segment set and the zstd decoder were reset
    /// when the context came back, and keep the capacity they grew to.
    /// </remarks>
    /// <param name="file">The file the next scan reads.</param>
    internal void Rebind(VortexFile file)
    {
        _file = file;
        Options = file.ReadOptions;
        int count = file.ArrayEncodingCount;
        if (_arrayEncodings.Length != count)
        {
            _arrayEncodings = count == 0 ? [] : new ArrayEncodingId[count];
        }

        for (int i = 0; i < count; i++)
        {
            _arrayEncodings[i] = file.GetArrayEncoding(i);
        }

        KeepTypes();
    }

    /// <summary>
    /// Readies a detached context a scan gave back for the next scan, under <paramref name="options"/>:
    /// a context made over an explicit encoding table, which a reader of another format decodes into.
    /// </summary>
    /// <param name="options">The read options the next scan decodes under.</param>
    internal void RebindDetached(VortexReadOptions options)
    {
        Options = options;
        KeepTypes();
    }

    /// <summary>
    /// Readies a context made over an encoding table (the constructor of ids), given back by a read, for the next read over
    /// <paramref name="arrayEncodingIds"/>: the ids resolved again only when they are not the ones the context holds, as the
    /// objects of one dataset share theirs; under <paramref name="options"/>, the default when null.
    /// </summary>
    internal void RebindEncodings(ReadOnlySpan<string> arrayEncodingIds, VortexReadOptions? options = null)
    {
        Options = options ?? VortexReadOptions.Default;
        KeepTypes();
        if (arrayEncodingIds.SequenceEqual(_arrayEncodingIds))
        {
            return;
        }

        int count = arrayEncodingIds.Length;
        _arrayEncodings = count == 0 ? [] : new ArrayEncodingId[count];
        _arrayEncodingIds = count == 0 ? [] : new string[count];
        Span<byte> scratch = stackalloc byte[64];
        for (int i = 0; i < count; i++)
        {
            string id = arrayEncodingIds[i] ?? throw new ArgumentNullException(nameof(arrayEncodingIds));
            _arrayEncodingIds[i] = id;
            int byteCount = Encoding.UTF8.GetByteCount(id);
            Span<byte> utf8 = byteCount <= scratch.Length ? scratch : new byte[byteCount];
            int written = Encoding.UTF8.GetBytes(id, utf8);
            _arrayEncodings[i] = EncodingRegistry.ResolveArray(utf8[..written]);
        }
    }

    /// <summary>The nodes past which a context starts another arena of dtypes, having met many schemas.</summary>
    private const int MostTypeNodes = 1024;

    /// <summary>The names past which a context starts another arena of dtypes.</summary>
    private const int MostTypeNames = 4096;

    /// <summary>
    /// Keeps the arena of dtypes for the next scan, unless the schemas the context met have filled it past
    /// <see cref="MostTypeNodes"/> nodes or <see cref="MostTypeNames"/> names: the dtypes of an arena let go stay
    /// readable through the batches that hold them.
    /// </summary>
    private void KeepTypes()
    {
        if (_types is { } types && (types.NodeCount > MostTypeNodes || types.NameCount > MostTypeNames))
        {
            _types = null;
        }
    }

    /// <summary>
    /// Undoes everything a scan set on this context, so that a later scan of any file may take it:
    /// the batch, the blocks its batches kept, the retained chunks it owns, the blobs and node
    /// checks it remembered -- facts about one file's bytes -- and every switch the scan set once.
    /// </summary>
    internal void Recycle()
    {
        ResetBatch();
        _batchCanonical.Reset();
        (_batchCanonical as RetainingArena)?.ForgetKept();

        // Kept again until the next scan names its account: the scan's own is let go with the scan.
        Account = MemoryAccount.Kept;
        AbandonRetained();
        if (_ownsRetained)
        {
            _retained?.Dispose();
        }

        _retained = null;
        _ownsRetained = true;
        _building = null;
        _child = null;
        VariantKeys = null;
        ZoneKeys = null;
        Granules = null;
        VariantsApart = false;
        ApartKeys = null;
        FewRowsOfChunks = false;
        TakenVariants = null;
        TakeNext = null;
        if (_pushed is { Reserve: { } reserve } reserving)
        {
            // What a split given up reserved and never closed goes back with the context.
            reserve.Close(reserving.Raised);
            reserving.Raised = 0;
            reserving.Reserve = null;
        }

        Along?.Clear();
        ForgetNodeTables();
        if (_memory is { } memory)
        {
            memory.Checks = default;
            memory.Blobs?.Forget();
            memory.RankKey = 0;
            memory.More?.Clear();
            memory.Slice?.Reset();
            memory.Slicing = false;
            memory.SliceBuilding = null;
        }

        if (_pushed is { } pushed)
        {
            pushed.Field = null;
            pushed.Predicate = null;
            pushed.Key = null;
            pushed.Fields = Layouts.FieldMask.All;
            pushed.FieldsHonoured = false;
            pushed.Reach?.Clear();
        }

        // The last file's layout tree and the predicates on it, which a context kept in the pool held alive.
        DictionaryCodes = default;
        PredicateAtNode = false;
        LiveBlocks = null;
        Metrics = null;
        KeepEncodings = false;
        Batch = 0;
        _file = null;
        Options = VortexReadOptions.Default;
    }

    /// <summary>
    /// Releases the batch's segments and the blocks the canonical arena rented, and closes what a split given up reserved:
    /// what <see cref="Recycle"/> gives back, for a context disposed without going back to the pool.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _batchCanonical.Reset();
        _memory?.Slice?.Reset();
        ForgetNodeTables();
        AbandonRetained();
        if (_ownsRetained)
        {
            _retained?.Dispose();
        }

        if (_pushed is { Reserve: { } reserve } reserving)
        {
            reserve.Close(reserving.Raised);
            reserving.Raised = 0;
            reserving.Reserve = null;
        }

        Segments.Dispose();
        Along?.Clear();
        Along?.Own?.Dispose();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static VortexFile ThrowDetached() =>
        throw new InvalidOperationException(
            "This ScanContext was created without a VortexFile; only its arenas and encoding " +
            "table are available.");
}
