using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Arrays;

/// <summary>The canonical forms a decode produces.</summary>
/// <remarks>
/// Map, union and variant dtypes have no form here: they are out of scope and reach the caller as
/// an unsupported-component error of kind "dtype". List and varbin encodings have no form of their
/// own either, because their decoders produce <c>ListView</c> and <c>VarBinView</c>.
/// </remarks>
internal enum CanonicalKind : byte
{
    /// <summary>All rows null; no buffers.</summary>
    Null = 0,

    /// <summary>A bit-packed, LSB-first boolean bitmap with a bit offset below 8.</summary>
    Bool = 1,

    /// <summary>Fixed-width primitive values.</summary>
    Primitive = 2,

    /// <summary>Fixed-point decimal values, little-endian two's complement.</summary>
    Decimal = 3,

    /// <summary>Arrow-style 16-byte views over zero or more data buffers.</summary>
    VarBinView = 4,

    /// <summary>Offsets plus sizes over a canonical elements child.</summary>
    ListView = 5,

    /// <summary>A canonical elements child read <c>FixedSize</c> at a time.</summary>
    FixedSizeList = 6,

    /// <summary>Named fields, each a canonical child.</summary>
    Struct = 7,

    /// <summary>An extension dtype wrapping a canonical storage child.</summary>
    Extension = 8,

    /// <summary>One element and a row count: every row resolves to the same window.</summary>
    /// <remarks>
    /// <para>
    /// The alternative is to tile -- write the element once and repeat it over the whole column --
    /// which charges a million rows of eight bytes eight megabytes to say one number. Keeping the
    /// element is orders of magnitude cheaper to build, and the consumer reads faster too, because
    /// one cache line is re-read where a whole column would have been walked.
    /// </para>
    /// <para>
    /// It is the only path: <c>ConstantCanonicalizer</c> emits it for every constant column and
    /// nothing tiles instead, so a decoder author meets this kind on the ordinary path.
    /// </para>
    /// <para>
    /// It ends in exactly two places: <see cref="CanonicalNode.Values"/> and the accessor behind
    /// <see cref="CanonicalNode.Views"/>. Both promise a contiguous array, which one element and a
    /// count cannot be, so both expand into a twin memoized on the record. Everything else keeps
    /// the form, and the filter does better than keep it: a comparison answers a whole constant
    /// column from one comparison and extremes from none. A decoder that wants a side table as a
    /// span uses <see cref="Decoders.Canonical.CanonicalSupport.ExpandIfConstant"/>.
    /// </para>
    /// <para>
    /// The covered dtypes are primitive, utf8 and binary, and not decimal:
    /// <see cref="CanonicalArena.AddConstant"/> carries no storage, precision or scale, so
    /// materializing a decimal constant would read them at their defaults and be refused for a
    /// buffer of the wrong width. Wiring decimal in means widening that builder first.
    /// </para>
    /// </remarks>
    Constant = 9,

    /// <summary>
    /// A 32-bit code per row into a child holding the distinct values in code order.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only produced when the scan asks for encoded delivery, and only for a column's own node: a
    /// decoder never receives one as a child. The node's validity is the row validity -- a null
    /// code, or a code naming a null value, is a null row -- so every reader of validity is right
    /// without looking at the codes. A null row's code is 0.
    /// </para>
    /// <para>
    /// The value accessors of <see cref="CanonicalNode"/> read through a canonical twin memoized on
    /// the record, as they do for a constant; a filter gathers the codes and shares the values, and
    /// a slice narrows the codes.
    /// </para>
    /// </remarks>
    Dictionary = 10,

    /// <summary>
    /// Exclusive 32-bit run ends relative to the node's row 0, and a child of one value per run.
    /// </summary>
    /// <remarks>
    /// Produced under the same conditions as <see cref="Dictionary"/>. The ends strictly increase,
    /// every run holds at least one row and the last end is the row count, so a slice rebases them
    /// rather than keeping an offset. The validity is the row validity, as for a dictionary.
    /// </remarks>
    RunEnd = 11,

    /// <summary>
    /// The values of a shredded variant's rows not put back together: a view a row, of a value that is not written, and
    /// what puts the values back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only produced for a scan whose consumer takes the rows as their shredding holds them and reads none, a job's
    /// writer. A row's view holds its value's size and the offset it would lie at, and names a buffer that is none
    /// (<see cref="Decoders.Canonical.CanonicalSupport.HollowBuffer"/>); a row whose value is taken as it is, or lies in
    /// its view, holds an ordinary view over the node's data buffers. The node's one child is the metadata of the same
    /// rows, which the values are put back under. What took the rows, and the first of them, is told beside the node by an
    /// arena that keeps such things (<see cref="CanonicalArena.NoteTaken"/>); a node that reaches an arena that keeps
    /// none has its values put back as it arrives.
    /// </para>
    /// <para>
    /// What sizes a node by its views' lengths reads this one as any views. The accessors that promise bytes read through
    /// a twin of ordinary views memoized on the record (<see cref="CanonicalArena.MaterializeShredded(int)"/>), the values
    /// then put back to the byte as the rebuild of the shredding read writes them; a slice narrows the views and keeps
    /// what puts them back.
    /// </para>
    /// </remarks>
    Shredded = 12,
}

/// <summary>
/// One decoded node: a view into a <see cref="CanonicalArena"/>.
/// </summary>
/// <remarks>
/// A <c>ref struct</c> for the same reason <see cref="ArrayNode"/> is: an index is meaningless once
/// its arena is <see cref="CanonicalArena.Reset"/>, and every buffer it names belongs to the
/// batch's segments rather than to the node.
/// </remarks>
internal readonly ref struct CanonicalNode
{
    private readonly CanonicalArena _arena;
    private readonly int _index;

    internal CanonicalNode(CanonicalArena arena, int index)
    {
        _arena = arena;
        _index = index;
    }

    /// <summary>This node's index in its arena.</summary>
    public int Index => _index;

    /// <summary>The arena this node belongs to.</summary>
    public CanonicalArena Arena => _arena;

    /// <summary>Which canonical form this node is in.</summary>
    public CanonicalKind Kind => _arena.RecordRef(_index).Kind;

    /// <summary>The dtype the node was decoded against, supplied top-down by its parent.</summary>
    public DType DType => _arena.RecordRef(_index).DType;

    /// <summary>Row count, also supplied top-down.</summary>
    public int Length => _arena.RecordRef(_index).Length;

    /// <summary>Per-row validity.</summary>
    public Validity Validity => _arena.RecordRef(_index).Validity;

    // ---------------------------------------------------------------------------------- Bool

    /// <summary>Bit-packed, LSB-first boolean bits.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.Bool"/>.</exception>
    public VortexBuffer Bits => RequireDecoded(CanonicalKind.Bool).BufferA;

    /// <summary>
    /// The bit position of row 0 inside the first byte, 0..7. Consumers must apply it; the bitmap
    /// is never shifted, because that would be an allocation and a copy per batch.
    /// </summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.Bool"/>.</exception>
    public int BitOffset => RequireDecoded(CanonicalKind.Bool).BitOffset;

    // ----------------------------------------------------------------------------- Primitive

    /// <summary>The values' physical type.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.Primitive"/>.</exception>
    public PType PType => RequireDescribed(CanonicalKind.Primitive).PType;

    /// <summary>
    /// <c>Length * PType.ByteWidth()</c> bytes for a Primitive, or
    /// <c>Length * DecimalStorage.ByteWidth(Storage)</c> little-endian bytes for a Decimal.
    /// </summary>
    /// <exception cref="VortexFormatException">The kind is neither Primitive nor Decimal.</exception>
    public VortexBuffer Values
    {
        get
        {
            ref readonly CanonicalRecord r = ref _arena.RecordRef(_index);
            if (r.Kind is CanonicalKind.Primitive or CanonicalKind.Decimal)
            {
                return r.BufferA;
            }

            // The constant form materializes here, and at the boundary `RequireMaterialized` draws
            // for a string column's views -- those two, and nowhere else. This property promises a
            // contiguous span of `Length` values, and one element plus a count cannot honour that
            // without expanding. Doing it at a boundary rather than per consumer spares every
            // reader of values -- the columns, the comparison kernels, the literal reader, row
            // encoding, the zone summariser -- a guard of its own.
            //
            // The gain survives for everyone who never asks: a scan that filters, takes, prunes or
            // writes back never materializes, and those are the paths the form was chosen for. The
            // cost falls exactly on the caller who demands a contiguous span, and it is paid once,
            // because the twin is memoized on the record. A dictionary or run-end node takes the
            // same boundary through `Decoded`, for every value accessor rather than these two.
            if (r.Kind == CanonicalKind.Constant)
            {
                return _arena.RecordRef(_arena.MaterializeConstant(_index)).BufferA;
            }

            ref readonly CanonicalRecord values = ref Decoded();
            if (values.Kind is not (CanonicalKind.Primitive or CanonicalKind.Decimal))
            {
                ArraysThrow.Kind(values.Kind, "Primitive or Decimal");
            }

            return values.BufferA;
        }
    }

    // ------------------------------------------------------------------------------- Decimal

    /// <summary>The decimal storage width.</summary>
    /// <remarks>
    /// Answered by a constant too, and without expanding it, unlike <see cref="Values"/>. A
    /// constant record has no storage field of its own -- one record shape serves every kind -- but
    /// it does not need one: its element was written at the width the column reports, and that
    /// width is what <c>FixedSize</c> holds. The precision and the scale come from the dtype, which
    /// every node carries.
    /// </remarks>
    /// <exception cref="VortexFormatException">The kind is neither Decimal nor a decimal Constant.</exception>
    public DecimalStorageType Storage
    {
        get
        {
            ref readonly CanonicalRecord r = ref _arena.RecordRef(_index);
            return r.Kind == CanonicalKind.Constant && r.DType.Kind == DTypeKind.Decimal
                ? DecimalStorage.FromByteWidth((int)r.FixedSize)
                : RequireDescribed(CanonicalKind.Decimal).Storage;
        }
    }

    /// <summary>The decimal precision, 1..76.</summary>
    /// <exception cref="VortexFormatException">The kind is neither Decimal nor a decimal Constant.</exception>
    public byte Precision
    {
        get
        {
            ref readonly CanonicalRecord r = ref _arena.RecordRef(_index);
            return r.Kind == CanonicalKind.Constant && r.DType.Kind == DTypeKind.Decimal
                ? r.DType.Precision
                : RequireDescribed(CanonicalKind.Decimal).Precision;
        }
    }

    /// <summary>The decimal scale.</summary>
    /// <exception cref="VortexFormatException">The kind is neither Decimal nor a decimal Constant.</exception>
    public sbyte Scale
    {
        get
        {
            ref readonly CanonicalRecord r = ref _arena.RecordRef(_index);
            return r.Kind == CanonicalKind.Constant && r.DType.Kind == DTypeKind.Decimal
                ? r.DType.Scale
                : RequireDescribed(CanonicalKind.Decimal).Scale;
        }
    }

    // ---------------------------------------------------------------------------- VarBinView

    /// <summary><c>Length * 16</c> bytes of Arrow-style views, 16-byte aligned.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.VarBinView"/>.</exception>
    public VortexBuffer Views => RequireMaterialized(CanonicalKind.VarBinView).BufferA;

    /// <summary>How many data buffers the views may reference.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.VarBinView"/>.</exception>
    public int DataBufferCount => RequireMaterialized(CanonicalKind.VarBinView).DataBufferCount;

    /// <summary>
    /// Every data buffer the views may reference, <see cref="DataBufferCount"/> of them, for a loop
    /// that resolves a row's buffer by its index rather than through <see cref="GetDataBuffer"/>.
    /// </summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.VarBinView"/>.</exception>
    internal ReadOnlySpan<VortexBuffer> DataBuffers
    {
        get
        {
            ref readonly CanonicalRecord r = ref RequireMaterialized(CanonicalKind.VarBinView);
            return _arena.DataBufferRange(r.DataBufferStart, r.DataBufferCount);
        }
    }

    /// <summary>Data buffer <paramref name="index"/>.</summary>
    /// <param name="index">0-based, below <see cref="DataBufferCount"/>.</param>
    /// <exception cref="VortexFormatException">The kind is wrong or the index is out of range.</exception>
    public VortexBuffer GetDataBuffer(int index)
    {
        ref readonly CanonicalRecord r = ref RequireMaterialized(CanonicalKind.VarBinView);
        if ((uint)index >= (uint)r.DataBufferCount)
        {
            return ArraysThrow.BufferIndex(index, r.DataBufferCount);
        }

        return _arena.DataBufferAt(r.DataBufferStart + index);
    }

    // ------------------------------------------------------------------------------ Shredded

    /// <summary>
    /// The views of a <see cref="CanonicalKind.Shredded"/> node as they lie, <c>Length * 16</c> bytes, those of the values
    /// not written among them: read for the rows' sizes, or by what carries the node on. No value is put back.
    /// </summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.Shredded"/>.</exception>
    internal VortexBuffer HollowViews => Require(CanonicalKind.Shredded).BufferA;

    /// <summary>The data buffers the views of a <see cref="CanonicalKind.Shredded"/> node that are not hollow name.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.Shredded"/>.</exception>
    internal ReadOnlySpan<VortexBuffer> HollowDataBuffers
    {
        get
        {
            ref readonly CanonicalRecord r = ref Require(CanonicalKind.Shredded);
            return _arena.DataBufferRange(r.DataBufferStart, r.DataBufferCount);
        }
    }

    /// <summary>The node of the metadata of a <see cref="CanonicalKind.Shredded"/> node's rows.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.Shredded"/>.</exception>
    internal int ShreddedMetadataIndex => _arena.ChildAt(Require(CanonicalKind.Shredded).ChildStart);

    // ------------------------------------------------------------------------------ ListView

    /// <summary>The canonical child holding the flattened elements.</summary>
    /// <exception cref="VortexFormatException">The kind is neither ListView nor FixedSizeList.</exception>
    public int ElementsIndex
    {
        get
        {
            ref readonly CanonicalRecord r = ref _arena.RecordRef(_index);
            if (r.Kind is not (CanonicalKind.ListView or CanonicalKind.FixedSizeList))
            {
                ArraysThrow.Kind(r.Kind, "ListView or FixedSizeList");
            }

            return _arena.ChildAt(r.ChildStart);
        }
    }

    /// <summary><see cref="Length"/> elements of <see cref="OffsetPType"/>.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.ListView"/>.</exception>
    public VortexBuffer Offsets => Require(CanonicalKind.ListView).BufferA;

    /// <summary><see cref="Length"/> elements of <see cref="SizePType"/>.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.ListView"/>.</exception>
    public VortexBuffer Sizes => Require(CanonicalKind.ListView).BufferB;

    /// <summary>Physical type of <see cref="Offsets"/>.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.ListView"/>.</exception>
    public PType OffsetPType => Require(CanonicalKind.ListView).PType;

    /// <summary>Physical type of <see cref="Sizes"/>.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.ListView"/>.</exception>
    public PType SizePType => Require(CanonicalKind.ListView).SizePType;

    // ------------------------------------------------------------------------- FixedSizeList

    /// <summary>
    /// Elements per row; the elements child holds <c>Length * FixedSize</c> of them. Zero is legal
    /// and upstream special-cases it, so never divide by it.
    /// </summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.FixedSizeList"/>.</exception>
    public uint FixedSize => Require(CanonicalKind.FixedSizeList).FixedSize;

    // -------------------------------------------------------------------------------- Struct

    /// <summary>Number of fields.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.Struct"/>.</exception>
    public int FieldCount => Require(CanonicalKind.Struct).ChildCount;

    /// <summary>The canonical child index of field <paramref name="field"/>.</summary>
    /// <param name="field">0-based, below <see cref="FieldCount"/>.</param>
    /// <exception cref="VortexFormatException">The kind is wrong or the index is out of range.</exception>
    public int GetFieldIndex(int field)
    {
        ref readonly CanonicalRecord r = ref Require(CanonicalKind.Struct);
        if ((uint)field >= (uint)r.ChildCount)
        {
            ArraysThrow.ChildIndex(field, r.ChildCount);
        }

        return _arena.ChildAt(r.ChildStart + field);
    }

    // ----------------------------------------------------------------------------- Extension

    /// <summary>The one element a <see cref="CanonicalKind.Constant"/> node repeats.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.Constant"/>.</exception>
    public ReadOnlySpan<byte> ConstantElement
    {
        get
        {
            ref readonly CanonicalRecord r = ref Require(CanonicalKind.Constant);
            return r.BufferA.Span[..(int)r.FixedSize];
        }
    }

    /// <summary>The canonical storage child; the extension's validity is the storage's.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.Extension"/>.</exception>
    public int StorageIndex
    {
        get
        {
            ref readonly CanonicalRecord r = ref Require(CanonicalKind.Extension);
            return _arena.ChildAt(r.ChildStart);
        }
    }

    // ------------------------------------------------------------------ Dictionary and RunEnd

    /// <summary><see cref="Length"/> little-endian <c>u32</c> codes, each below the values' length.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.Dictionary"/>.</exception>
    public VortexBuffer Codes => Require(CanonicalKind.Dictionary).BufferA;

    /// <summary>One little-endian <c>u32</c> exclusive end per run, relative to row 0.</summary>
    /// <exception cref="VortexFormatException">The kind is not <see cref="CanonicalKind.RunEnd"/>.</exception>
    public VortexBuffer RunEnds => Require(CanonicalKind.RunEnd).BufferA;

    /// <summary>The child holding a dictionary's distinct values or a run-end node's run values.</summary>
    /// <exception cref="VortexFormatException">The kind is neither Dictionary nor RunEnd.</exception>
    public int EncodedValuesIndex
    {
        get
        {
            ref readonly CanonicalRecord r = ref _arena.RecordRef(_index);
            if (r.Kind is not (CanonicalKind.Dictionary or CanonicalKind.RunEnd))
            {
                ArraysThrow.Kind(r.Kind, "Dictionary or RunEnd");
            }

            return _arena.ChildAt(r.ChildStart);
        }
    }

    private ref readonly CanonicalRecord Require(CanonicalKind kind)
    {
        ref readonly CanonicalRecord r = ref _arena.RecordRef(_index);
        if (r.Kind != kind)
        {
            ArraysThrow.Kind(r.Kind, kind.ToString());
        }

        return ref r;
    }

    /// <summary>
    /// The record the value accessors read: this node's, or the canonical twin of a dictionary or
    /// run-end node, materialized once and memoized.
    /// </summary>
    private ref readonly CanonicalRecord Decoded()
    {
        CanonicalKind kind = _arena.RecordRef(_index).Kind;
        if (kind is not (CanonicalKind.Dictionary or CanonicalKind.RunEnd))
        {
            return ref _arena.RecordRef(_index);
        }

        // Taken after the materialization, which may grow the record array.
        return ref _arena.RecordRef(_arena.MaterializeEncoded(_index));
    }

    /// <summary><see cref="Require"/> over <see cref="Decoded"/>.</summary>
    private ref readonly CanonicalRecord RequireDecoded(CanonicalKind kind)
    {
        ref readonly CanonicalRecord r = ref _arena.RecordRef(_index);
        if (r.Kind == kind)
        {
            return ref r;
        }

        ref readonly CanonicalRecord twin = ref Decoded();
        if (twin.Kind != kind)
        {
            ArraysThrow.Kind(twin.Kind, kind.ToString());
        }

        return ref twin;
    }

    /// <summary>
    /// <see cref="Require"/> over the record whose physical fields describe the values: a
    /// dictionary's or a run-end node's values child describes them without a decode.
    /// </summary>
    private ref readonly CanonicalRecord RequireDescribed(CanonicalKind kind)
    {
        ref readonly CanonicalRecord r = ref _arena.RecordRef(_index);
        if (r.Kind == kind)
        {
            return ref r;
        }

        if (r.Kind is not (CanonicalKind.Dictionary or CanonicalKind.RunEnd))
        {
            ArraysThrow.Kind(r.Kind, kind.ToString());
        }

        ref readonly CanonicalRecord values = ref _arena.RecordRef(_arena.ChildAt(r.ChildStart));
        if (values.Kind != kind)
        {
            ArraysThrow.Kind(values.Kind, kind.ToString());
        }

        return ref values;
    }

    /// <summary>
    /// <see cref="Require"/>, except that a constant standing for <paramref name="kind"/> expands
    /// into its materialized twin first.
    /// </summary>
    /// <remarks>
    /// The same boundary <see cref="Values"/> draws, for the accessors that promise a contiguous
    /// array of something else -- the views of a string column. One element and a count cannot
    /// honour that promise either, and a caller asking for views is asking for the expansion by
    /// asking for the views.
    /// </remarks>
    private ref readonly CanonicalRecord RequireMaterialized(CanonicalKind kind)
    {
        ref readonly CanonicalRecord r = ref _arena.RecordRef(_index);
        if (r.Kind != CanonicalKind.Constant)
        {
            if (r.Kind is CanonicalKind.Dictionary or CanonicalKind.RunEnd)
            {
                return ref RequireDecoded(kind);
            }

            if (r.Kind == CanonicalKind.Shredded)
            {
                // Asking for the views of values not put back is asking for them to be: taken after, as below.
                ref readonly CanonicalRecord put = ref _arena.RecordRef(_arena.MaterializeShredded(_index));
                if (put.Kind != kind)
                {
                    ArraysThrow.Kind(put.Kind, kind.ToString());
                }

                return ref put;
            }

            if (r.Kind != kind)
            {
                ArraysThrow.Kind(r.Kind, kind.ToString());
            }

            return ref r;
        }

        // Taken after the expansion: committing the twin's record may have grown the backing
        // array, and `r` would then point at a block nobody reads any more.
        ref readonly CanonicalRecord twin = ref _arena.RecordRef(_arena.MaterializeConstant(_index));
        if (twin.Kind != kind)
        {
            ArraysThrow.Kind(twin.Kind, kind.ToString());
        }

        return ref twin;
    }
}

/// <summary>
/// The pooled store behind <see cref="CanonicalNode"/>. Owned by a <see cref="ScanContext"/>,
/// reset per batch keeping its blocks for the next (<see cref="ResetKeepingBlocks"/>), and
/// <see cref="Reset"/> once its scan is done.
/// </summary>
internal partial class CanonicalArena
{
    private CanonicalRecord[] _records;
    private int _recordCount;

    private int[] _children;
    private int _childCount;

    private VortexBuffer[] _dataBuffers;
    private int _dataBufferCount;

    // Blocks handed out by Allocate, returned to the pool on Reset, and the idle ones
    // ResetKeepingBlocks kept from the batch before. Never handed to a caller as an owner, because a
    // decoder neither retains nor releases anything. Chained through the blocks themselves, in a
    // ring, so that a batch renting more of them than the one before allocates nothing, and so that
    // keeping them costs no reference of its own.
    //
    // The field holds the ring's cursor, the block rented last, and the idle blocks make the run just
    // ahead of it, in the order the batch before rented them. A batch renting the sizes the one
    // before rented finds each at the cursor's next, and a rent that finds another size class there
    // looks a few blocks further before it goes to the pool: a rent never walks the blocks already
    // handed out. While small allocations are carved from a slab, the field holds the slab, outside
    // the ring, and the slab's next is the cursor.
    private BlockOwner? _owned;

    // How much of the slab small allocations have carved, or -1 when none has been made since the
    // slab was put back in the ring. The pool's smallest block is 4 KiB, which a buffer of one row
    // would otherwise hold whole: a writer holding a chunk that came as one-row batches would take a
    // block per column per row, gigabytes for a chunk of a few columns. The first slab is that
    // smallest block and each next one doubles up to 64 KiB, so that an arena with one small buffer
    // holds one smallest block, and one carving thousands rents a block per 64 KiB of them. The slab
    // sits in front of the ring, so that it costs no reference of its own on every arena of every
    // scan and every write.
    private int _slabUsed = -1;

    // The longest zero bytes a column of the batch asked for (Zeros), in a block of the batch's; empty for none.
    private VortexBuffer _zeros;

    // The 64-bit words ArenaWords has built for a bool node, by node index, until the arena is reset.
    // Kept beside the records rather than in each of them, so that an arena nobody asks for words
    // pays nothing for them: sixteen bytes a record is a kilobyte at the default capacity, on every
    // arena of every scan and every write.
    private VortexBuffer[]? _words;

    // The runs copies place the values of their primitive leaves in, one a leaf by its path from the root copied
    // (CopyFrom's placeRows), and the nodes placed there, by index in the high word and path in the low one: rows that wait
    // in a writer's transit for their chunk, copied in one after another, lie end to end, and the concatenation that sends
    // them out borrows them whole. Made by the first placement, emptied with the records.
    private System.Collections.Generic.Dictionary<int, ValueRun>? _runs;
    private System.Collections.Generic.List<long>? _placed;

    // The strings made of a dictionary's entries, by the node of the entries, for every window of its codes to share.
    private System.Collections.Generic.List<(int Entries, string?[] Texts)>? _texts;

    private readonly BlockPool _pool;

    /// <summary>
    /// Told of each arena the constructor for the tests makes, which the tests hold until the test that made it ends: an
    /// arena's buffers are pointers the collector does not follow, and one a test dropped could be taken while the library
    /// still read it. Null, and nothing is told, outside the tests.
    /// </summary>
    internal static Action<CanonicalArena>? Made;

    /// <summary>The pool the arena rents its blocks from: the library's, or a test's that observes its rents.</summary>
    internal BlockPool Pool => _pool;

    /// <summary>
    /// Whom the arena's blocks are counted for from now on: the work its nodes are built for, a scan's, a query's, a
    /// writer's. A block rented before keeps the account it was rented under until it is given back.
    /// </summary>
    internal MemoryAccount Account
    {
        get => _account;
        set
        {
            _account = value;
            _builder = null;
        }
    }

    // Whom the blocks are counted for while a batch is built, once it is its reader's (HandOver); null while it is built.
    private MemoryAccount _account;
    private MemoryAccount? _builder;

    /// <summary>
    /// The batch built is its reader's, until the arena is reset: what the reader decodes in it, a dictionary's values or a
    /// selection's rows, is counted with the rest of the process (<see cref="MemoryAccount.Kept"/>). Whoever built it could be
    /// refused a block and build it again; its reader could not.
    /// </summary>
    internal void HandOver()
    {
        if (_builder is null)
        {
            _builder = _account;
            _account = MemoryAccount.Kept;
        }
    }

    /// <summary>
    /// Creates an arena whose blocks are its caller's, counted nowhere: for the tests, the benchmarks and the tools. Banned in
    /// the library (<c>BannedSymbols.txt</c>), whose arenas name the account of their work.
    /// </summary>
    /// <param name="initialCapacity">Hint for the record array's initial size. Must be positive.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="initialCapacity"/> is not positive.</exception>
    public CanonicalArena(int initialCapacity = 64)
        : this(initialCapacity, MemoryAccount.Caller, MemoryAccount.Pool)
    {
        Made?.Invoke(this);
    }

    /// <summary>Creates an arena whose blocks come from the library's pool, counted for <paramref name="account"/>.</summary>
    /// <param name="initialCapacity">Hint for the record array's initial size. Must be positive.</param>
    /// <param name="account">Whom the arena's blocks are counted for.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="initialCapacity"/> is not positive.</exception>
    public CanonicalArena(int initialCapacity, MemoryAccount account)
        : this(initialCapacity, account, MemoryAccount.Pool)
    {
    }

    /// <summary>Creates an arena backed by an explicit pool. Tests use this to observe rentals.</summary>
    /// <param name="initialCapacity">Hint for the record array's initial size. Must be positive.</param>
    /// <param name="account">Whom the arena's blocks are counted for.</param>
    /// <param name="pool">The pool <see cref="Allocate(int, int)"/> rents from.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="initialCapacity"/> is not positive.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="account"/> or <paramref name="pool"/> is null.</exception>
    public CanonicalArena(int initialCapacity, MemoryAccount account, BlockPool pool)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialCapacity);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(pool);
        _records = new CanonicalRecord[initialCapacity];
        _children = new int[initialCapacity];
        _dataBuffers = new VortexBuffer[8];
        _pool = pool;
        _account = account;
    }

    /// <summary>
    /// Reserves <paramref name="count"/> contiguous child slots and returns the first one.
    /// </summary>
    /// <param name="count">How many child slots this node needs; zero is legal.</param>
    /// <returns>The first reserved slot in the arena's child array.</returns>
    /// <remarks>
    /// <para>
    /// Both <see cref="CopyFrom"/> and <see cref="ReferenceFrom"/> have to place a node's new
    /// child indices contiguously, and cannot know them until each child has been copied -- which
    /// appends records, and children, of its own. Gathering them into a temporary array first
    /// would cost one managed allocation per node with children, on a path a batch walks.
    /// </para>
    /// <para>
    /// The arena already owns a growable child array, and reserving in it needs no second buffer:
    /// this node takes [start, start + count), and every deeper copy reserves above that, so the
    /// block is contiguous by construction rather than by replay. Nothing is shared between calls,
    /// between arenas or between threads -- which a thread-static scratch would have been, so an
    /// <c>await</c> introduced anywhere in this recursion would silently make two logical flows
    /// share one buffer.
    /// </para>
    /// <para>
    /// The slots hold whatever they held; the caller fills every one of them before the node that
    /// names them is committed.
    /// </para>
    /// </remarks>
    private int ReserveChildren(int count)
    {
        int start = _childCount;
        int needed = start + count;
        if (needed > _children.Length)
        {
            int capacity = _children.Length;
            while (capacity < needed)
            {
                capacity = Grow(capacity);
            }

            Array.Resize(ref _children, capacity);
        }

        _childCount = needed;
        return start;
    }

    /// <summary>Number of decoded nodes currently held.</summary>
    public int NodeCount => _recordCount;

    /// <summary>Node <paramref name="index"/>.</summary>
    /// <param name="index">0-based, below <see cref="NodeCount"/>.</param>
    /// <exception cref="VortexFormatException">The index is out of range.</exception>
    public CanonicalNode GetNode(int index)
    {
        if ((uint)index >= (uint)_recordCount)
        {
            ArraysThrow.CanonicalIndex(index, _recordCount);
        }

        return new CanonicalNode(this, index);
    }

    /// <summary>
    /// Clears the counts and returns every block <see cref="Allocate(int, int)"/> handed out,
    /// leaving the backing arrays allocated.
    /// </summary>
    public void Reset()
    {
        BlockOwner? owner = Unchain();
        while (owner is not null)
        {
            // Unlinked before it goes back, because the pool may hand it to another arena at once.
            BlockOwner? next = owner.NextOwned;
            owner.NextOwned = null;
            owner.Idle = false;
            _pool.Return(owner);
            owner = next;
        }

        Clear();
    }

    /// <summary>
    /// The bytes of every block the arena holds, those handed out and the idle ones kept for the
    /// next batch alike: what the arena keeps from the pool, by the blocks' capacities.
    /// </summary>
    /// <param name="classShare">
    /// The largest share, over the pool's size classes, of what a class keeps parked at most that
    /// the arena's blocks of that class come to: past 1, the pool could not take them all back.
    /// </param>
    internal long HeldBytes(out double classShare)
    {
        // A block's class is its capacity's power of two, which a pooled block's capacity is.
        Span<long> byClass = stackalloc long[32];
        byClass.Clear();
        long held = 0;
        BlockOwner? cursor = _owned;
        if (_slabUsed >= 0)
        {
            held += cursor!.Capacity;
            byClass[System.Numerics.BitOperations.Log2((uint)cursor.Capacity)] += cursor.Capacity;
            cursor = cursor.NextOwned;
        }

        if (cursor is not null)
        {
            BlockOwner owner = cursor;
            do
            {
                owner = owner.NextOwned!;
                held += owner.Capacity;
                byClass[System.Numerics.BitOperations.Log2((uint)owner.Capacity)] += owner.Capacity;
            }
            while (owner != cursor);
        }

        classShare = 0;
        for (int log = 0; log < byClass.Length; log++)
        {
            if (byClass[log] != 0)
            {
                classShare = Math.Max(classShare, (double)byClass[log] / _pool.ClassCeilingBytes(1 << log));
            }
        }

        return held;
    }

    /// <summary>
    /// Clears the counts and keeps the blocks this batch used in the ring, idle, in the order it
    /// rented them, for the next batch's allocations of the same size classes, returning those the
    /// batch before kept and this one did not take.
    /// </summary>
    /// <remarks>
    /// A scan's batches allocate the same blocks batch after batch, and a block rented back from
    /// the pool costs a lock and two interlocked adds, one each way: on batches sized to the
    /// first-level cache, as many as the decode of a small column. A block kept is also the memory
    /// the batch before wrote last, still in the cache. A block another holder still references
    /// goes back as <see cref="Reset"/> gives it, and <see cref="Reset"/> returns what is kept.
    /// </remarks>
    internal void ResetKeepingBlocks()
    {
        BlockOwner? owner = Unchain();
        BlockOwner? first = null;
        BlockOwner? last = null;
        while (owner is not null)
        {
            BlockOwner? next = owner.NextOwned;
            if (!owner.Idle && owner.RefCount == 1 && owner.IsFor(_builder ?? _account))
            {
                owner.Idle = true;
                if (last is null)
                {
                    first = owner;
                }
                else
                {
                    last.NextOwned = owner;
                }

                last = owner;
            }
            else
            {
                owner.NextOwned = null;
                owner.Idle = false;
                _pool.Return(owner);
            }

            owner = next;
        }

        if (last is not null)
        {
            last.NextOwned = first;
        }

        _owned = last;
        Clear();
    }

    /// <summary>
    /// Every block of the arena in one chain, from the cursor's next to the cursor, the slab put
    /// behind the cursor first; the arena holds none of them after it.
    /// </summary>
    private BlockOwner? Unchain()
    {
        BlockOwner? cursor = Settle();
        _owned = null;
        if (cursor is null)
        {
            return null;
        }

        BlockOwner head = cursor.NextOwned!;
        cursor.NextOwned = null;
        return head;
    }

    /// <summary>Puts the slab, while there is one, in the ring behind the cursor, as the block rented last, and returns the cursor.</summary>
    private BlockOwner? Settle()
    {
        if (_slabUsed < 0)
        {
            return _owned;
        }

        BlockOwner slab = _owned!;
        _slabUsed = -1;
        return _owned = Behind(slab.NextOwned, slab);
    }

    /// <summary>Links <paramref name="owner"/> into the ring behind <paramref name="cursor"/>, and returns it as the new cursor.</summary>
    private static BlockOwner Behind(BlockOwner? cursor, BlockOwner owner)
    {
        if (cursor is null)
        {
            owner.NextOwned = owner;
        }
        else
        {
            owner.NextOwned = cursor.NextOwned;
            cursor.NextOwned = owner;
        }

        return owner;
    }

    private void Clear()
    {
        if (_builder is { } builder)
        {
            _account = builder;
            _builder = null;
        }

        _slabUsed = -1;
        _zeros = default;

        // The words view blocks the reset has just returned or kept, and a node that takes one of
        // these indices after it is another node.
        if (_words is not null)
        {
            Array.Clear(_words, 0, Math.Min(_recordCount, _words.Length));
        }

        Forget(_recordCount);
        _recordCount = 0;
        _childCount = 0;
        _dataBufferCount = 0;

        // The runs view blocks the reset has just returned or kept, and the nodes placed in them are gone.
        _runs?.Clear();
        _placed?.Clear();
        _texts?.Clear();
    }

    /// <summary>
    /// The strings of the entries of a dictionary, node <paramref name="entries"/>: null where none was made yet, for whoever
    /// reads an entry first to make. The rows of a batch are read a window at a time, and each window would make its own.
    /// </summary>
    internal string?[] TextsOf(int entries)
    {
        _texts ??= [];
        foreach ((int known, string?[] texts) in _texts)
        {
            if (known == entries)
            {
                return texts;
            }
        }

        string?[] made = new string?[RecordRef(entries).Length];
        _texts.Add((entries, made));
        return made;
    }

    /// <summary>How many idle blocks a rent looks at, from the cursor on, before it rents from the pool.</summary>
    /// <remarks>
    /// A batch renting the sizes the one before rented finds its block at the first. A slab is
    /// found past the blocks the batch before rented while it carved, 64 of them for a full slab of
    /// kilobyte buffers, and an idle block a batch passes over stays ahead of the cursor for the next
    /// rent of its class. The bound keeps a batch whose sizes have nothing to do with the last one's
    /// linear in its rents.
    /// </remarks>
    private const int IdleReach = 64;

    /// <summary>
    /// A block of <paramref name="length"/> bytes: an idle one of its size class from the run ahead
    /// of the cursor, or one rented from the pool. A block to hand out goes behind the cursor and
    /// becomes it; a slab leaves the ring.
    /// </summary>
    private BlockOwner Rent(int length, int alignment, bool slab)
    {
        BlockOwner? cursor = _slabUsed < 0 ? _owned : _owned!.NextOwned;
        if (cursor is not null && cursor.NextOwned!.Idle)
        {
            BlockOwner.CheckLengthAndAlignment(length, alignment);
            int capacity = _pool.CapacityFor(length);
            BlockOwner previous = cursor;
            BlockOwner owner = cursor.NextOwned;
            for (int reach = IdleReach; ;)
            {
                if (owner.Capacity == capacity)
                {
                    owner.Idle = false;
                    owner.ResetForRent(length);
                    if (slab)
                    {
                        if (owner == previous)
                        {
                            cursor = null;
                        }
                        else
                        {
                            previous.NextOwned = owner.NextOwned;
                            if (owner == cursor)
                            {
                                cursor = previous;
                            }
                        }

                        owner.NextOwned = null;
                    }
                    else if (owner != cursor)
                    {
                        if (previous != cursor)
                        {
                            previous.NextOwned = owner.NextOwned;
                            owner.NextOwned = cursor.NextOwned;
                            cursor.NextOwned = owner;
                        }

                        cursor = owner;
                    }

                    SetCursor(cursor);
                    return owner;
                }

                // The run ends at the first block this batch took, or at the cursor itself when
                // the batch has taken none.
                if (owner == cursor || --reach == 0 || !owner.NextOwned!.Idle)
                {
                    break;
                }

                previous = owner;
                owner = owner.NextOwned;
            }
        }

        BlockOwner rented = _pool.Rent(Account, length, alignment);
        if (!slab)
        {
            SetCursor(Behind(cursor, rented));
        }

        return rented;
    }

    /// <summary>
    /// A block of <paramref name="length"/> bytes on the arena's account and out of its batch: bytes a decode reads and its
    /// result seldom does. <see cref="Settle(BlockOwner, ReadOnlySpan{int})"/> ends it.
    /// </summary>
    internal BlockOwner RentApart(int length, int alignment) => _pool.Rent(Account, length, alignment);

    /// <summary>
    /// Ends block <paramref name="apart"/> of <see cref="RentApart"/>: the batch's, returned with its other blocks, when one of
    /// <paramref name="nodes"/> reads it; given back now otherwise, for the next column's.
    /// </summary>
    /// <param name="apart">The block.</param>
    /// <param name="nodes">What was decoded from it and is kept; a negative index is none.</param>
    internal unsafe void Settle(BlockOwner apart, ReadOnlySpan<int> nodes)
    {
        ReadOnlySpan<byte> bytes = apart.Buffer.Span;
        byte* start = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(bytes));
        foreach (int node in nodes)
        {
            if (node >= 0 && Reads(node, start, start + bytes.Length))
            {
                SetCursor(Behind(_slabUsed < 0 ? _owned : _owned!.NextOwned, apart));
                return;
            }
        }

        _pool.Return(apart);
    }

    /// <summary>Whether a buffer of node <paramref name="nodeIndex"/>, or of a node it holds, lies in <c>[start, end)</c>.</summary>
    private unsafe bool Reads(int nodeIndex, byte* start, byte* end)
    {
        CanonicalRecord record = RecordRef(nodeIndex);
        if (Lies(record.BufferA, start, end) || Lies(record.BufferB, start, end) || Lies(KeptWords(nodeIndex), start, end))
        {
            return true;
        }

        foreach (VortexBuffer data in DataBufferRange(record.DataBufferStart, record.DataBufferCount))
        {
            if (Lies(data, start, end))
            {
                return true;
            }
        }

        if (record.Validity.Kind == ValidityKind.Bitmap && Reads(record.Validity.CanonicalNodeIndex, start, end))
        {
            return true;
        }

        for (int i = 0; i < record.ChildCount; i++)
        {
            if (Reads(ChildAt(record.ChildStart + i), start, end))
            {
                return true;
            }
        }

        return HasTwin(in record) && Reads(record.Materialized, start, end);
    }

    /// <summary>Whether <paramref name="record"/> has a materialized twin, which only the kinds that are not one have a place for.</summary>
    private static bool HasTwin(in CanonicalRecord record) =>
        record.Kind is CanonicalKind.Constant or CanonicalKind.Dictionary or CanonicalKind.RunEnd or CanonicalKind.Shredded && record.Materialized >= 0;

    private static unsafe bool Lies(VortexBuffer buffer, byte* start, byte* end)
    {
        if (buffer.Length == 0)
        {
            return false;
        }

        byte* at = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(buffer.Span));
        return at >= start && at < end;
    }

    private void SetCursor(BlockOwner? cursor)
    {
        if (_slabUsed < 0)
        {
            _owned = cursor;
        }
        else
        {
            _owned!.NextOwned = cursor;
        }
    }

    // ------------------------------------------------------------------------------- builders

    /// <summary>Adds an all-null node.</summary>
    /// <param name="dtype">The dtype this node produces.</param>
    /// <param name="length">Row count.</param>
    /// <returns>The new node's index.</returns>
    public int AddNull(DType dtype, int length)
    {
        CanonicalRecord r = New(CanonicalKind.Null, dtype, length, Validity.AllInvalid);
        return Commit(ref r);
    }

    /// <summary>Adds a boolean node.</summary>
    /// <param name="dtype">The dtype this node produces.</param>
    /// <param name="length">Row count.</param>
    /// <param name="validity">Per-row validity.</param>
    /// <param name="bits">Bit-packed, LSB-first values.</param>
    /// <param name="bitOffset">Bit position of row 0 inside the first byte, 0..7.</param>
    /// <returns>The new node's index.</returns>
    /// <exception cref="VortexFormatException">
    /// <paramref name="bitOffset"/> is outside 0..7, or <paramref name="bits"/> is too short for
    /// <paramref name="length"/> bits at that offset.
    /// </exception>
    public int AddBool(DType dtype, int length, Validity validity, VortexBuffer bits, int bitOffset)
    {
        if ((uint)bitOffset > 7)
        {
            ArraysThrow.Format($"Bool bit offset {bitOffset} is outside [0, 7].");
        }

        long neededBytes = ((long)bitOffset + length + 7) / 8;
        if (neededBytes > bits.Length)
        {
            ArraysThrow.Format(
                $"A Bool array of {length} bits at offset {bitOffset} needs {neededBytes} bytes; " +
                $"the buffer holds {bits.Length}.");
        }

        CanonicalRecord r = New(CanonicalKind.Bool, dtype, length, validity);
        r.BufferA = bits;
        r.BitOffset = bitOffset;
        return Commit(ref r);
    }

    /// <summary>Adds a fixed-width primitive node.</summary>
    /// <param name="dtype">The dtype this node produces.</param>
    /// <param name="length">Row count.</param>
    /// <param name="validity">Per-row validity.</param>
    /// <param name="ptype">The values' physical type.</param>
    /// <param name="values">Exactly <c>length * ptype.ByteWidth()</c> bytes.</param>
    /// <returns>The new node's index.</returns>
    /// <exception cref="VortexFormatException">
    /// <paramref name="ptype"/> is undefined or <paramref name="values"/> is the wrong length.
    /// </exception>
    public int AddPrimitive(DType dtype, int length, Validity validity, PType ptype, VortexBuffer values)
    {
        if (!PTypeExtensions.IsDefined(ptype))
        {
            ArraysThrow.Format($"PType tag {(byte)ptype} is not defined.");
        }

        RequireExactLength(values.Length, length, ptype.ByteWidth(), "Primitive");
        CanonicalRecord r = New(CanonicalKind.Primitive, dtype, length, validity);
        r.PType = ptype;
        r.BufferA = values;
        return Commit(ref r);
    }

    /// <summary>Adds a constant node: one element, repeated <paramref name="length"/> times.</summary>
    /// <param name="dtype">The dtype this node produces, which is the element's own dtype.</param>
    /// <param name="length">Row count.</param>
    /// <param name="validity">Per-row validity, as for any other node.</param>
    /// <param name="element">The one value's bytes, in the canonical form its dtype implies.</param>
    /// <returns>The new node's index.</returns>
    /// <remarks>
    /// <para>
    /// The element's width is kept in <c>FixedSize</c> rather than derived from the dtype, so that
    /// one record shape serves a primitive, a decimal and a string of any length without this
    /// method having to know the table of widths.
    /// </para>
    /// <para>
    /// For a string or a blob the element is the value itself, not a 16-byte view of it. A view
    /// names a buffer and an offset, which is a fact about a layout this node does not have; the
    /// value is the fact that survives, and <c>MaterializeConstant</c> is where it becomes views
    /// again. The empty string is then a legitimate element, which is why the emptiness check below
    /// is asked of the dtype rather than of the span.
    /// </para>
    /// </remarks>
    /// <exception cref="VortexFormatException">
    /// <paramref name="element"/> is empty for a dtype whose values never are.
    /// </exception>
    public int AddConstant(DType dtype, int length, Validity validity, ReadOnlySpan<byte> element)
    {
        if (element.IsEmpty && dtype.Kind is not (DTypeKind.Utf8 or DTypeKind.Binary))
        {
            ArraysThrow.Format("A constant node needs an element; none was given.");
        }

        VortexBuffer stored = AllocateUninitialized(element.Length, 1, out Span<byte> into);
        element.CopyTo(into);

        CanonicalRecord r = New(CanonicalKind.Constant, dtype, length, validity);
        r.BufferA = stored;
        r.FixedSize = (uint)element.Length;
        return Commit(ref r);
    }

    /// <summary>Expands a constant node into a materialized twin, once.</summary>
    /// <param name="nodeIndex">A node of kind <see cref="CanonicalKind.Constant"/>.</param>
    /// <returns>The twin's index: a Primitive, Decimal or VarBinView node holding `Length` copies.</returns>
    /// <remarks>
    /// Memoized on the record, so a caller that walks a column row by row through
    /// <c>PrimitiveColumn.this[int]</c> pays the expansion once rather than per access. The twin is
    /// a new node: records are referenced by index all over the arena, and rewriting this one in
    /// place would change what every holder of that index sees.
    /// </remarks>
    internal int MaterializeConstant(int nodeIndex)
    {
        ref CanonicalRecord source = ref RecordRefMutable(nodeIndex);
        if (source.Kind != CanonicalKind.Constant)
        {
            ArraysThrow.Kind(source.Kind, "Constant");
        }

        if (source.Materialized >= 0)
        {
            return source.Materialized;
        }

        int width = (int)source.FixedSize;
        ReadOnlySpan<byte> element = source.BufferA.Span[..width];
        DType dtype = source.DType;
        int rows = source.Length;
        Validity validity = source.Validity;

        int twin;
        if (dtype.Kind is DTypeKind.Utf8 or DTypeKind.Binary)
        {
            twin = MaterializeConstantViews(dtype, rows, validity, element);
        }
        else
        {
            VortexBuffer values = AllocateUninitialized(
                checked(rows * width), width, out Span<byte> writable);
            Decoders.Compressed.RowKernels.Tile(writable, element);

            // The storage comes from the element's width, not from the record's own fields: a
            // constant record has no storage of its own, and reading one would hand `AddDecimal` a
            // zeroed triple it refuses. The element was written at the width the column reports,
            // which is what `FixedSize` holds, so the width is the storage.
            twin = dtype.Kind == DTypeKind.Decimal
                ? AddDecimal(
                    dtype, rows, validity, Types.Numerics.DecimalStorage.FromByteWidth(width),
                    dtype.Precision, dtype.Scale, values)
                : AddPrimitive(dtype, rows, validity, dtype.PType, values);
        }

        // Re-taken after the Add: committing a record may have grown the backing array, so the
        // earlier `ref` can be pointing at a block nobody reads any more.
        RecordRefMutable(nodeIndex).Materialized = twin;
        return twin;
    }

    /// <summary>
    /// The <see cref="DTypeKind.Utf8"/> and <see cref="DTypeKind.Binary"/> arm of
    /// <see cref="MaterializeConstant"/>: <paramref name="rows"/> views over one copy of the value.
    /// </summary>
    /// <remarks>
    /// One heap copy whatever the row count, because every row names the same bytes -- so the twin
    /// costs sixteen bytes a row plus the value, not the value a row. A value of twelve bytes or
    /// fewer rides inside its view and the heap buffer is not allocated at all, which is the common
    /// case for the short strings a column turns out to be constant on.
    /// </remarks>
    private int MaterializeConstantViews(
        DType dtype, int rows, Validity validity, ReadOnlySpan<byte> value)
    {
        const int ViewSize = Decoders.Canonical.CanonicalSupport.ViewSize;

        VortexBuffer views = AllocateUninitialized(
            checked(rows * ViewSize), ViewSize, out Span<byte> writable);
        if (rows == 0)
        {
            return AddVarBinView(dtype, 0, validity, views, default);
        }

        Span<byte> first = writable[..ViewSize];
        if (value.Length <= Decoders.Canonical.CanonicalSupport.MaxInlineViewLength)
        {
            // WriteInlineView leaves the bytes past the value untouched, so the first view is
            // cleared before it is written and then tiled -- the zero-fill of one view rather than
            // of the whole buffer.
            first.Clear();
            Decoders.Canonical.CanonicalSupport.WriteInlineView(first, value);
            Decoders.Compressed.RowKernels.Tile(writable, first);
            return AddVarBinView(dtype, rows, validity, views, default);
        }

        VortexBuffer data = AllocateUninitialized(value.Length, 1, out Span<byte> heap);
        value.CopyTo(heap);
        Decoders.Canonical.CanonicalSupport.WriteReferenceView(
            first, value.Length, value, bufferIndex: 0, offset: 0);
        Decoders.Compressed.RowKernels.Tile(writable, first);

        Span<VortexBuffer> single = stackalloc VortexBuffer[1];
        single[0] = data;
        return AddVarBinView(dtype, rows, validity, views, single);
    }

    /// <summary>Adds a decimal node.</summary>
    /// <param name="dtype">The dtype this node produces.</param>
    /// <param name="length">Row count.</param>
    /// <param name="validity">Per-row validity.</param>
    /// <param name="storage">The storage width.</param>
    /// <param name="precision">The dtype's precision.</param>
    /// <param name="scale">The dtype's scale.</param>
    /// <param name="values">Exactly <c>length * DecimalStorage.ByteWidth(storage)</c> bytes, little-endian.</param>
    /// <returns>The new node's index.</returns>
    /// <exception cref="VortexFormatException">
    /// <paramref name="storage"/> is undefined or <paramref name="values"/> is the wrong length.
    /// </exception>
    public int AddDecimal(
        DType dtype,
        int length,
        Validity validity,
        DecimalStorageType storage,
        byte precision,
        sbyte scale,
        VortexBuffer values)
    {
        if (!DecimalStorage.IsDefined(storage))
        {
            ArraysThrow.Format($"Decimal storage tag {(byte)storage} is not defined; 0..5 are.");
        }

        RequireExactLength(values.Length, length, DecimalStorage.ByteWidth(storage), "Decimal");
        CanonicalRecord r = New(CanonicalKind.Decimal, dtype, length, validity);
        r.Storage = storage;
        r.Precision = precision;
        r.Scale = scale;
        r.BufferA = values;
        return Commit(ref r);
    }

    /// <summary>Adds an Arrow-style varbin view node.</summary>
    /// <param name="dtype">The dtype this node produces.</param>
    /// <param name="length">Row count.</param>
    /// <param name="validity">Per-row validity.</param>
    /// <param name="views">Exactly <c>length * 16</c> bytes.</param>
    /// <param name="dataBuffers">The buffers the views may reference.</param>
    /// <returns>The new node's index.</returns>
    /// <exception cref="VortexFormatException"><paramref name="views"/> is the wrong length.</exception>
    public int AddVarBinView(
        DType dtype,
        int length,
        Validity validity,
        VortexBuffer views,
        ReadOnlySpan<VortexBuffer> dataBuffers) =>
        AddVarBinView(dtype, length, validity, views, dataBuffers, padded: false);

    /// <summary>
    /// <see cref="AddVarBinView(DType, int, Validity, VortexBuffer, ReadOnlySpan{VortexBuffer})"/>, saying
    /// whether this library's kernels wrote the views, every inline value zero past its bytes
    /// (<see cref="CanonicalRecord.PaddedViews"/>), and, when its data buffers keep a run of repeated values' bytes once,
    /// the data bytes it stands for (<see cref="CanonicalRecord.SharesBytes"/>), -1 for none.
    /// </summary>
    internal int AddVarBinView(
        DType dtype,
        int length,
        Validity validity,
        VortexBuffer views,
        ReadOnlySpan<VortexBuffer> dataBuffers,
        bool padded,
        long standsFor = -1)
    {
        RequireExactLength(views.Length, length, 16, "VarBinView");
        CanonicalRecord r = New(CanonicalKind.VarBinView, dtype, length, validity);
        r.BufferA = views;
        r.PaddedViews = padded;
        if (standsFor >= 0)
        {
            r.SharesBytes = true;
            r.SharedDataBytes = checked((uint)standsFor);
        }
        r.DataBufferStart = _dataBufferCount;
        r.DataBufferCount = dataBuffers.Length;
        for (int i = 0; i < dataBuffers.Length; i++)
        {
            AddDataBuffer(dataBuffers[i]);
        }

        return Commit(ref r);
    }

    /// <summary>Adds a list-view node.</summary>
    /// <param name="dtype">The dtype this node produces.</param>
    /// <param name="length">Row count.</param>
    /// <param name="validity">Per-row validity.</param>
    /// <param name="elementsIndex">The canonical child holding the flattened elements.</param>
    /// <param name="offsets">Exactly <c>length * offsetPType.ByteWidth()</c> bytes.</param>
    /// <param name="offsetPType">Physical type of <paramref name="offsets"/>.</param>
    /// <param name="sizes">Exactly <c>length * sizePType.ByteWidth()</c> bytes.</param>
    /// <param name="sizePType">Physical type of <paramref name="sizes"/>.</param>
    /// <returns>The new node's index.</returns>
    /// <exception cref="VortexFormatException">A ptype is undefined or a buffer is the wrong length.</exception>
    public int AddListView(
        DType dtype,
        int length,
        Validity validity,
        int elementsIndex,
        VortexBuffer offsets,
        PType offsetPType,
        VortexBuffer sizes,
        PType sizePType)
    {
        if (!PTypeExtensions.IsDefined(offsetPType) || !PTypeExtensions.IsDefined(sizePType))
        {
            ArraysThrow.Format("ListView offset and size ptypes must be defined tags.");
        }

        RequireExactLength(offsets.Length, length, offsetPType.ByteWidth(), "ListView offsets");
        RequireExactLength(sizes.Length, length, sizePType.ByteWidth(), "ListView sizes");
        RequireChild(elementsIndex);

        CanonicalRecord r = New(CanonicalKind.ListView, dtype, length, validity);
        r.PType = offsetPType;
        r.SizePType = sizePType;
        r.BufferA = offsets;
        r.BufferB = sizes;
        r.ChildStart = AddChild(elementsIndex);
        r.ChildCount = 1;
        return Commit(ref r);
    }

    /// <summary>Adds a fixed-size-list node.</summary>
    /// <param name="dtype">The dtype this node produces.</param>
    /// <param name="length">Row count.</param>
    /// <param name="validity">Per-row validity.</param>
    /// <param name="elementsIndex">The canonical child holding <c>length * size</c> elements.</param>
    /// <param name="size">Elements per row; zero is legal.</param>
    /// <returns>The new node's index.</returns>
    public int AddFixedSizeList(DType dtype, int length, Validity validity, int elementsIndex, uint size)
    {
        RequireChild(elementsIndex);
        CanonicalRecord r = New(CanonicalKind.FixedSizeList, dtype, length, validity);
        r.FixedSize = size;
        r.ChildStart = AddChild(elementsIndex);
        r.ChildCount = 1;
        return Commit(ref r);
    }

    /// <summary>Adds a struct node.</summary>
    /// <param name="dtype">The dtype this node produces.</param>
    /// <param name="length">Row count.</param>
    /// <param name="validity">Per-row validity.</param>
    /// <param name="fieldIndices">One canonical child index per field, in dtype order.</param>
    /// <returns>The new node's index.</returns>
    public int AddStruct(DType dtype, int length, Validity validity, ReadOnlySpan<int> fieldIndices)
    {
        CanonicalRecord r = New(CanonicalKind.Struct, dtype, length, validity);
        r.ChildStart = _childCount;
        r.ChildCount = fieldIndices.Length;
        for (int i = 0; i < fieldIndices.Length; i++)
        {
            RequireChild(fieldIndices[i]);
            AddChild(fieldIndices[i]);
        }

        return Commit(ref r);
    }

    /// <summary>Adds an extension node. Its validity is the storage child's.</summary>
    /// <param name="dtype">The extension dtype.</param>
    /// <param name="length">Row count.</param>
    /// <param name="storageIndex">The canonical storage child.</param>
    /// <returns>The new node's index.</returns>
    public int AddExtension(DType dtype, int length, int storageIndex)
    {
        RequireChild(storageIndex);
        Validity validity = GetNode(storageIndex).Validity;
        CanonicalRecord r = New(CanonicalKind.Extension, dtype, length, validity);
        r.ChildStart = AddChild(storageIndex);
        r.ChildCount = 1;
        return Commit(ref r);
    }

    /// <summary>
    /// The node under another dtype of the same physical shape: a column written non-nullable and
    /// read as nullable. A new record over the same buffers and children; an extension's storage is
    /// retyped with it, since the extension's nullability is its storage's.
    /// </summary>
    /// <param name="nodeIndex">The node.</param>
    /// <param name="dtype">The dtype the new record declares; the caller has checked it has the node's shape.</param>
    /// <returns>The new record's index.</returns>
    internal int Retyped(int nodeIndex, DType dtype)
    {
        CanonicalRecord record = RecordRef(nodeIndex);
        if (record.Kind == CanonicalKind.Extension)
        {
            int storage = Retyped(ChildAt(record.ChildStart), dtype.StorageType);
            return AddExtension(dtype, record.Length, storage);
        }

        record.DType = dtype;
        if (record.Validity.Kind == ValidityKind.NonNullable && dtype.Nullability == Nullability.Nullable)
        {
            record.Validity = Validity.AllValid;
        }

        return Commit(ref record);
    }

    /// <summary>
    /// Adds a node of <paramref name="kind"/> with only the four common fields set. Decoders reach
    /// it through <see cref="ArrayDecodeContext.NewCanonical"/>; prefer the typed builders above,
    /// which validate their buffers.
    /// </summary>
    /// <param name="kind">The canonical form.</param>
    /// <param name="dtype">The dtype this node produces.</param>
    /// <param name="length">Row count.</param>
    /// <param name="validity">Per-row validity.</param>
    /// <returns>The new node's index.</returns>
    /// <exception cref="VortexFormatException">
    /// <paramref name="kind"/> is not a defined value, or is an encoded form, which has no bare shape.
    /// </exception>
    public int AddBare(CanonicalKind kind, DType dtype, int length, Validity validity)
    {
        if ((uint)kind > (uint)CanonicalKind.Constant)
        {
            ArraysThrow.Format($"CanonicalKind {(byte)kind} has no bare form; 0..9 do.");
        }

        CanonicalRecord r = New(kind, dtype, length, validity);
        return Commit(ref r);
    }

    /// <summary>
    /// Materializes <paramref name="byteLength"/> zeroed bytes owned by this arena, for decoders
    /// that must produce values rather than borrow them.
    /// </summary>
    /// <param name="byteLength">
    /// Size in bytes. It must already have been validated against the decoded row count: this
    /// method has no way to tell a legitimate 8 MiB column from a file-supplied length that was
    /// never capped.
    /// </param>
    /// <param name="alignment">A power of two in <c>[1, VortexLimits.MaxAlignment]</c>.</param>
    /// <returns>A non-owning view over the block, valid until the next <see cref="Reset"/> call.</returns>
    /// <remarks>
    /// The block is zero-filled. The pool hands back recycled blocks, and letting a decoder that
    /// writes only part of a buffer - a bitmap's trailing bits, a short last FastLanes block -
    /// publish the rest would leak whatever the previous batch, or the previous process activity,
    /// left there.
    /// </remarks>
    /// <exception cref="VortexFormatException">
    /// <paramref name="byteLength"/> is negative or <paramref name="alignment"/> is out of range.
    /// </exception>
    public VortexBuffer Allocate(int byteLength, int alignment) => Allocate(byteLength, alignment, out _);

    /// <summary>
    /// <paramref name="byteLength"/> zero bytes to read and never to write: the same ones for every column of the batch that
    /// asks for as many or fewer, the views of a column of nulls, the values of one no reader reads.
    /// </summary>
    /// <param name="byteLength">Size in bytes, already validated against the row count.</param>
    /// <param name="alignment">A power of two in <c>[1, VortexLimits.MaxAlignment]</c>.</param>
    /// <returns>A non-owning view over them, valid until the next <see cref="Reset"/> call.</returns>
    /// <remarks>
    /// A shredded variant is null in most of its chunks where its residual lies: its metadata's views and its value's, of
    /// two columns, were four blocks of sixteen bytes a row, cleared one after the other, 24 MB of the 35 MB a census of
    /// a day's metrics rented.
    /// </remarks>
    internal VortexBuffer Zeros(int byteLength, int alignment)
    {
        if (_zeros.Length < byteLength || _zeros.Alignment < alignment || byteLength == 0)
        {
            VortexBuffer zeros = Allocate(byteLength, alignment);
            if (byteLength > 0)
            {
                _zeros = zeros;
            }

            return zeros;
        }

        return _zeros.Slice(0, byteLength);
    }

    /// <summary>
    /// <see cref="Allocate(int, int, out Span{byte})"/> without the zero-fill. The caller must write
    /// every byte of <paramref name="destination"/> before anything reads it.
    /// </summary>
    /// <param name="byteLength">Size in bytes, already validated against the row count.</param>
    /// <param name="alignment">A power of two in <c>[1, VortexLimits.MaxAlignment]</c>.</param>
    /// <param name="destination">The writable block, holding whatever was in it before.</param>
    /// <returns>A non-owning view over the same bytes.</returns>
    /// <remarks>
    /// <para>
    /// A separate method rather than a flag, because the failure mode is silent. The blocks come
    /// from a pool that has held other files' bytes, so a buffer this hands out and the caller does
    /// not completely fill exposes those bytes as column values. That is data disclosure, not a
    /// wrong answer, and it passes every differential test whose oracle is another run of this
    /// reader over the same file. A boolean argument would let a call site acquire the fast path by
    /// accident; a distinct name cannot be typed by mistake.
    /// </para>
    /// <para>
    /// The oracle that can catch it is the cross-check against the reference implementation, which
    /// reads what this library wrote with code that did not produce the bytes.
    /// </para>
    /// <para>
    /// <b>Eligibility is "provably writes every byte", not "probably".</b> A decoder whose
    /// zero-width or zero-length branch falls through to the buffer's existing contents is not
    /// eligible, however rare that branch is - a bit-packed decoder at bit width 0 qualifies only
    /// because it clears the span itself rather than inheriting a cleared one.
    /// </para>
    /// </remarks>
    public VortexBuffer AllocateUninitialized(int byteLength, int alignment, out Span<byte> destination)
    {
        if ((uint)byteLength <= SmallAllocation)
        {
            return Carve(byteLength, alignment, out destination);
        }

        BlockOwner owner = Rent(byteLength, alignment, slab: false);
        destination = owner.WritableSpan;
        return owner.Buffer;
    }
    /// <summary>
    /// <see cref="Allocate(int, int)"/>, additionally handing back a writable span over the block.
    /// This is the only way a decoder gets writable memory: a decoder that news up a
    /// <c>byte[]</c> breaks the per-batch zero-allocation invariant, and one that writes into a
    /// <see cref="VortexBuffer"/> that came from the file corrupts the mapped file.
    /// </summary>
    /// <param name="byteLength">Size in bytes, already validated against the row count.</param>
    /// <param name="alignment">A power of two in <c>[1, VortexLimits.MaxAlignment]</c>.</param>
    /// <param name="destination">The writable block, zero-filled.</param>
    /// <returns>A non-owning view over the same bytes.</returns>
    /// <exception cref="VortexFormatException">
    /// <paramref name="byteLength"/> is negative or <paramref name="alignment"/> is out of range.
    /// </exception>
    public VortexBuffer Allocate(int byteLength, int alignment, out Span<byte> destination)
    {
        VortexBuffer buffer = AllocateUninitialized(byteLength, alignment, out destination);
        destination.Clear();
        return buffer;
    }

    // ------------------------------------------------------------------------------ internals

    /// <summary>The largest allocation carved from a slab rather than rented a block of its own.</summary>
    private const int SmallAllocation = 1024;

    /// <summary>The first slab of an arena: the pool's smallest block.</summary>
    private const int FirstSlabBytes = 4 * 1024;

    /// <summary>The largest slab: sixteen of the pool's smallest blocks.</summary>
    private const int LargestSlabBytes = 64 * 1024;

    /// <summary>
    /// <paramref name="byteLength"/> bytes at the next boundary of <paramref name="alignment"/> in
    /// the slab, a new slab when the current one cannot hold them. Returned with the arena's other
    /// blocks on <see cref="Reset"/>, as the blocks rented one by one are.
    /// </summary>
    private unsafe VortexBuffer Carve(int byteLength, int alignment, out Span<byte> destination)
    {
        int exponent = BlockOwner.CheckLengthAndAlignment(byteLength, alignment);
        int start = (_slabUsed + alignment - 1) & -alignment;
        BlockOwner? slab = _slabUsed < 0 ? null : _owned;
        if (slab is null || start + byteLength > slab.Length)
        {
            int slabBytes = slab is null ? FirstSlabBytes : Math.Min(slab.Length * 2, LargestSlabBytes);

            // The full slab goes into the ring as a block of this batch, and the next one comes out
            // of it, or out of the pool.
            Settle();
            slab = Rent(slabBytes, VortexLimits.MaxAlignment, slab: true);
            slab.NextOwned = _owned;
            _owned = slab;
            start = 0;
        }

        _slabUsed = start + byteLength;
        destination = slab.WritableSpan.Slice(start, byteLength);
        return VortexBuffer.FromPointer(
            (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(destination)), byteLength, exponent);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref readonly CanonicalRecord RecordRef(int index)
    {
        if ((uint)index >= (uint)_recordCount)
        {
            ArraysThrow.CanonicalIndex(index, _recordCount);
        }

        return ref _records[index];
    }

    /// <summary>The same record, writable: for the memos that repoint a node once it has been read.</summary>
    /// <param name="index">The node's index.</param>
    /// <returns>A mutable reference into the record array.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref CanonicalRecord RecordRefMutable(int index)
    {
        if ((uint)index >= (uint)_recordCount)
        {
            ArraysThrow.CanonicalIndex(index, _recordCount);
        }

        return ref _records[index];
    }

    /// <summary>The words kept for node <paramref name="index"/>, or an empty buffer when none are.</summary>
    /// <param name="index">The node's index.</param>
    internal VortexBuffer KeptWords(int index) =>
        _words is { } words && (uint)index < (uint)words.Length ? words[index] : default;

    /// <summary>Keeps <paramref name="words"/> for node <paramref name="index"/> until the arena is reset.</summary>
    /// <param name="index">The node's index, below <see cref="NodeCount"/>.</param>
    /// <param name="words">A block of this arena holding the node's words.</param>
    internal void KeepWords(int index, VortexBuffer words)
    {
        if (_words is null || index >= _words.Length)
        {
            Array.Resize(ref _words, _records.Length);
        }

        _words[index] = words;
    }

    /// <summary>The retained node that node <paramref name="index"/> views, or none: see <see cref="RetainingArena"/>.</summary>
    /// <param name="index">The node's index.</param>
    internal virtual CanonicalOrigin OriginOf(int index) => default;

    /// <summary>
    /// Records that node <paramref name="index"/> views <paramref name="origin"/>, until the arena is
    /// reset, when the arena takes part in retention: see <see cref="RetainingArena"/>.
    /// </summary>
    /// <param name="index">The node's index, below <see cref="NodeCount"/>.</param>
    /// <param name="origin">What <see cref="OriginOf"/> said of the node it was made from.</param>
    internal virtual void NoteOrigin(int index, CanonicalOrigin origin)
    {
    }

    /// <summary>
    /// What was taken of the rows of node <paramref name="index"/> beside the node, and the row of it the node's first row
    /// is: none, but for an arena that takes part in retention (<see cref="RetainingArena"/>), which keeps it until it is
    /// reset.
    /// </summary>
    /// <param name="index">The node's index.</param>
    /// <param name="taken">What was taken: a shredding of a variant column's rows.</param>
    /// <param name="first">The row of what was taken that the node's row 0 is.</param>
    internal virtual bool TryTaken(int index, out ITakenRows? taken, out int first)
    {
        taken = null;
        first = 0;
        return false;
    }

    /// <summary>
    /// Records that <paramref name="taken"/> holds what was taken of the rows of node <paramref name="index"/>, the node's
    /// row 0 its row <paramref name="first"/>, until the arena is reset, when the arena takes part in retention: see
    /// <see cref="RetainingArena"/>. Whoever reads it owes the lifetime of what was taken, which is that of the arena whose
    /// node it was taken of. With <paramref name="owned"/>, what was taken is carved from this arena, which tells it once
    /// it is reset (<see cref="ITakenRows.Forgotten"/>); otherwise it is another arena's, told beside a node lent from it.
    /// False when the arena keeps nothing of it.
    /// </summary>
    internal virtual bool NoteTaken(int index, ITakenRows taken, int first, bool owned = false) => false;

    /// <summary>
    /// What was taken of a node's rows beside the node, carved from the arena the node lies in, which tells it once it is
    /// reset (<see cref="NoteTaken"/>): it then holds nothing, and may take other rows.
    /// </summary>
    internal interface ITakenRows
    {
        /// <summary>The arena that held what was taken is reset.</summary>
        void Forgotten();

        /// <summary>
        /// Writes the values not written of the rows from <paramref name="first"/> on, <paramref name="count"/> of the rows
        /// taken, each where its view of <paramref name="views"/> says it lies, <paramref name="origin"/> bytes before
        /// <paramref name="into"/>, in the bytes it says it takes: what a <see cref="CanonicalKind.Shredded"/> node's values
        /// are put back by (<see cref="MaterializeShredded(int, ITakenRows, int)"/>). The rows' metadata is in
        /// <paramref name="metadataViews"/> over <paramref name="metadataBuffers"/>.
        /// </summary>
        void Rebuild(
            int first, int count, ReadOnlySpan<byte> views, ReadOnlySpan<byte> metadataViews, ReadOnlySpan<VortexBuffer> metadataBuffers,
            Span<byte> into, int origin);
    }

    /// <summary>
    /// Takes over one reference to <paramref name="owner"/>, whose bytes nodes of the arena view, until the arena is reset; false,
    /// and nothing taken, when the arena takes no part in retention (<see cref="RetainingArena"/>).
    /// </summary>
    internal virtual bool TryHold(SegmentOwner owner) => false;

    /// <summary>Whether <see cref="TryHold"/> takes what it is given.</summary>
    internal virtual bool Holds => false;

    /// <summary>Drops what the arena kept of its first <paramref name="records"/> nodes beside the records, as it is reset.</summary>
    /// <param name="records">The nodes the arena held.</param>
    private protected virtual void Forget(int records)
    {
    }

    internal int ChildAt(int slot)
    {
        if ((uint)slot >= (uint)_childCount)
        {
            ArraysThrow.CanonicalIndex(slot, _childCount);
        }

        return _children[slot];
    }

    internal VortexBuffer DataBufferAt(int slot)
    {
        if ((uint)slot >= (uint)_dataBufferCount)
        {
            return ArraysThrow.BufferIndex(slot, _dataBufferCount);
        }

        return _dataBuffers[slot];
    }

    /// <summary>
    /// Data buffers <paramref name="start"/> to <paramref name="start"/> + <paramref name="count"/>.
    /// A buffer added later may move the list, but not the entries of this span, which stay valid.
    /// A record without buffers has no start worth reading.
    /// </summary>
    internal ReadOnlySpan<VortexBuffer> DataBufferRange(int start, int count) =>
        count == 0 ? default : _dataBuffers.AsSpan(0, _dataBufferCount).Slice(start, count);

    private static CanonicalRecord New(CanonicalKind kind, DType dtype, int length, Validity validity)
    {
        if (length < 0)
        {
            ArraysThrow.Format($"A canonical node cannot have {length} rows.");
        }

        return new CanonicalRecord
        {
            Kind = kind,
            DType = dtype,
            Length = length,
            Validity = validity,
            Materialized = -1,
            ChildStart = -1,
            DataBufferStart = -1,
        };
    }

    private static void RequireExactLength(int actual, int length, int width, string what)
    {
        long expected = (long)length * width;
        if (actual != expected)
        {
            ArraysThrow.Format(
                $"A canonical {what} of {length} rows needs exactly {expected} bytes; the buffer " +
                $"holds {actual}.");
        }
    }

    private void RequireChild(int index)
    {
        if ((uint)index >= (uint)_recordCount)
        {
            ArraysThrow.CanonicalIndex(index, _recordCount);
        }
    }

    private int AddChild(int nodeIndex)
    {
        if (_childCount == _children.Length)
        {
            Array.Resize(ref _children, Grow(_children.Length));
        }

        int slot = _childCount;
        _children[slot] = nodeIndex;
        _childCount = slot + 1;
        return slot;
    }

    private void AddDataBuffer(VortexBuffer buffer)
    {
        if (_dataBufferCount == _dataBuffers.Length)
        {
            Array.Resize(ref _dataBuffers, Grow(_dataBuffers.Length));
        }

        _dataBuffers[_dataBufferCount++] = buffer;
    }

    /// <summary>Doubles a full array, refusing to overflow into a negative capacity.</summary>
    private static int Grow(int capacity)
    {
        if (capacity > int.MaxValue / 2)
        {
            ArraysThrow.Format($"A canonical arena of more than {capacity} entries cannot be allocated.");
        }

        return Math.Max(capacity * 2, 4);
    }

    /// <summary>
    /// The bytes a node and everything under it occupy, counted once per buffer.
    /// </summary>
    /// <param name="nodeIndex">The node.</param>
    /// <returns>The total, in bytes.</returns>
    /// <exception cref="VortexFormatException"><paramref name="nodeIndex"/> is out of range.</exception>
    /// <remarks>
    /// It exists for the writer's repartitioner, which decides when a block is large enough, and
    /// "large enough" is a size in uncompressed bytes because that is the only size available
    /// before the block is compressed. A shared buffer is counted once per reference: the figure is
    /// a budget, not an allocation report.
    /// </remarks>
    internal long ByteSize(int nodeIndex) => Size(nodeIndex, named: false);

    /// <summary>
    /// <see cref="ByteSize"/>, counting of a <see cref="CanonicalKind.VarBinView"/>'s data buffers
    /// only the bytes its views name: a window of a larger batch keeps that batch's whole heap, of
    /// which its own rows name a part. It reads every view, where <see cref="ByteSize"/> reads the
    /// buffers' lengths alone.
    /// </summary>
    /// <param name="nodeIndex">The node to size.</param>
    /// <returns>The bytes its rows hold.</returns>
    /// <exception cref="VortexFormatException"><paramref name="nodeIndex"/> is out of range.</exception>
    internal long NamedBytes(int nodeIndex) => Size(nodeIndex, named: true);

    /// <summary>
    /// The bytes the views of <see cref="CanonicalKind.VarBinView"/> node <paramref name="nodeIndex"/> name in its data
    /// buffers, those past an inline value's, however its buffers keep them: what a copy of each row's bytes holds.
    /// </summary>
    internal long NamedDataBytes(int nodeIndex)
    {
        ref readonly CanonicalRecord record = ref RecordRef(nodeIndex);
        return ViewedBytes(record.BufferA.Span, record.Length);
    }

    /// <summary>
    /// <see cref="NamedBytes"/> and <see cref="NamedDataBytes"/> of <see cref="CanonicalKind.VarBinView"/> node
    /// <paramref name="nodeIndex"/> together, from one walk of its views, where asking each walks them once.
    /// </summary>
    internal (long Named, long Data) NamedAndDataBytes(int nodeIndex)
    {
        CanonicalRecord record = RecordRef(nodeIndex);
        long data = ViewedBytes(record.BufferA.Span, record.Length);
        long named = record.BufferA.Length + record.BufferB.Length + data;
        if (record.Validity.Kind == ValidityKind.Bitmap)
        {
            named += Size(record.Validity.CanonicalNodeIndex, named: true);
        }

        for (int i = 0; i < record.ChildCount; i++)
        {
            named += Size(_children[record.ChildStart + i], named: true);
        }

        return (named, data);
    }

    /// <summary>
    /// The data bytes <see cref="CanonicalKind.VarBinView"/> node <paramref name="nodeIndex"/> stands for when its buffers
    /// keep a run of repeated values' bytes once (<see cref="CanonicalRecord.SharesBytes"/>); -1 when they hold what it holds.
    /// </summary>
    internal long StandsFor(int nodeIndex)
    {
        ref readonly CanonicalRecord record = ref RecordRef(nodeIndex);
        return record.SharesBytes ? record.SharedDataBytes : -1;
    }

    /// <summary>
    /// Marks <see cref="CanonicalKind.VarBinView"/> node <paramref name="nodeIndex"/>, whose buffers keep a run of repeated
    /// values' bytes once, as standing for <paramref name="bytes"/> data bytes (<see cref="CanonicalRecord.SharesBytes"/>).
    /// </summary>
    internal void StandFor(int nodeIndex, long bytes)
    {
        ref CanonicalRecord record = ref RecordRefMutable(nodeIndex);
        record.SharesBytes = true;
        record.SharedDataBytes = checked((uint)bytes);
    }

    private long Size(int nodeIndex, bool named)
    {
        if ((uint)nodeIndex >= (uint)_recordCount)
        {
            ArraysThrow.CanonicalIndex(nodeIndex, _recordCount);
        }

        CanonicalRecord record = _records[nodeIndex];
        long total = record.BufferA.Length + record.BufferB.Length;

        // A view of a value not written tells the bytes it names as any view does.
        if (named && record.Kind is CanonicalKind.VarBinView or CanonicalKind.Shredded)
        {
            total += ViewedBytes(record.BufferA.Span, record.Length);
        }
        else
        {
            for (int i = 0; i < record.DataBufferCount; i++)
            {
                total += _dataBuffers[record.DataBufferStart + i].Length;
            }
        }

        if (record.Validity.Kind == ValidityKind.Bitmap)
        {
            total += Size(record.Validity.CanonicalNodeIndex, named);
        }

        // The child of values not put back is their rows' metadata, which the variant they are of holds and counts.
        for (int i = 0; record.Kind != CanonicalKind.Shredded && i < record.ChildCount; i++)
        {
            total += Size(_children[record.ChildStart + i], named);
        }

        return total;
    }

    /// <summary>
    /// The heap bytes a compact copy of <paramref name="rows"/> views keeps, and the last row it reads up to: the length of
    /// each view that is not inline, the views read up to the last row. Sharing repeats, a view that names the bytes the one
    /// before it that is not inline names counted once, as the copy keeps them once, and the views read up to the last that
    /// is not inline, -1 for none (<see cref="CompactVarBinView"/>).
    /// </summary>
    private static (long Bytes, int Last) GatheredBytes(ReadOnlySpan<byte> views, int rows, bool shareRepeats)
    {
        if (!shareRepeats)
        {
            return (ViewedBytes(views, rows), rows - 1);
        }

        const uint MaxInline = Decoders.Canonical.CanonicalSupport.MaxInlineViewLength;
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(views[..(rows * Decoders.Canonical.CanonicalSupport.ViewSize)]);
        long bytes = 0;
        int last = -1;
        uint lastSize = 0;
        uint lastIndex = uint.MaxValue;
        uint lastOffset = 0;
        for (int j = 0; j < rows; j++)
        {
            int w = j * 4;
            uint size = words[w];
            if (size <= MaxInline)
            {
                continue;
            }

            last = j;
            if (size == lastSize && words[w + 2] == lastIndex && words[w + 3] == lastOffset)
            {
                continue;
            }

            bytes += size;
            lastSize = size;
            lastIndex = words[w + 2];
            lastOffset = words[w + 3];
        }

        return (bytes, last);
    }

    /// <summary>The heap bytes <paramref name="rows"/> views name: the length of each that is not inline.</summary>
    /// <remarks>
    /// Every view of a batch's text columns, once per batch: on Arm, four views a load with their
    /// sizes gathered into one register, masked to the out-of-line ones and added widening into
    /// sixty-four-bit lanes, eight views a step on two sums.
    /// </remarks>
    private static unsafe long ViewedBytes(ReadOnlySpan<byte> views, int rows)
    {
        const int ViewSize = Decoders.Canonical.CanonicalSupport.ViewSize;
        const uint MaxInline = Decoders.Canonical.CanonicalSupport.MaxInlineViewLength;

        ReadOnlySpan<byte> used = views[..(rows * ViewSize)];
        long bytes = 0;
        int row = 0;
        if (AdvSimd.Arm64.IsSupported)
        {
            fixed (byte* from = used)
            {
                Vector128<uint> inline = Vector128.Create(MaxInline);
                Vector128<ulong> first = Vector128<ulong>.Zero;
                Vector128<ulong> second = Vector128<ulong>.Zero;
                for (; row <= rows - 8; row += 8)
                {
                    Vector128<uint> a = AdvSimd.Arm64.Load4xVector128AndUnzip((uint*)(from + (row * ViewSize))).Value1;
                    Vector128<uint> b = AdvSimd.Arm64.Load4xVector128AndUnzip((uint*)(from + ((row + 4) * ViewSize))).Value1;
                    first = AdvSimd.AddPairwiseWideningAndAdd(first, a & Vector128.GreaterThan(a, inline));
                    second = AdvSimd.AddPairwiseWideningAndAdd(second, b & Vector128.GreaterThan(b, inline));
                }

                bytes = (long)Vector128.Sum(first + second);
            }
        }
        else if (Vector512.IsHardwareAccelerated)
        {
            // Four views a load as they lie: their lengths are lanes 0, 4, 8 and 12, kept where they
            // pass the inline limit and zeroed elsewhere, so the register read as eight 64-bit
            // lanes holds each out-of-line length in the low half of a lane and adds without
            // widening.
            ref uint from = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(used));
            Vector512<uint> inline = Vector512.Create(MaxInline);
            Vector512<uint> lengths = Vector512.Create(
                uint.MaxValue, 0, 0, 0, uint.MaxValue, 0, 0, 0, uint.MaxValue, 0, 0, 0, uint.MaxValue, 0, 0, 0);
            Vector512<ulong> sum = Vector512<ulong>.Zero;
            for (; row <= rows - 4; row += 4)
            {
                Vector512<uint> views4 = Vector512.LoadUnsafe(ref from, (nuint)(row * 4));
                sum += (views4 & Vector512.GreaterThan(views4, inline) & lengths).AsUInt64();
            }

            bytes = (long)Vector512.Sum(sum);
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            // The same, two views a load on two sums: their lengths lanes 0 and 4.
            ref uint from = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(used));
            Vector256<uint> inline = Vector256.Create(MaxInline);
            Vector256<uint> lengths = Vector256.Create(uint.MaxValue, 0, 0, 0, uint.MaxValue, 0, 0, 0);
            Vector256<ulong> first = Vector256<ulong>.Zero;
            Vector256<ulong> second = Vector256<ulong>.Zero;
            for (; row <= rows - 4; row += 4)
            {
                Vector256<uint> a = Vector256.LoadUnsafe(ref from, (nuint)(row * 4));
                Vector256<uint> b = Vector256.LoadUnsafe(ref from, (nuint)((row + 2) * 4));
                first += (a & Vector256.GreaterThan(a, inline) & lengths).AsUInt64();
                second += (b & Vector256.GreaterThan(b, inline) & lengths).AsUInt64();
            }

            bytes = (long)Vector256.Sum(first + second);
        }

        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(used);
        for (int word = row * (ViewSize / sizeof(uint)); word < words.Length; word += ViewSize / sizeof(uint))
        {
            uint length = words[word];
            bytes += length > MaxInline ? length : 0u;
        }

        return bytes;
    }

    /// <summary>
    /// <see cref="ReferenceFrom"/> for a node lent to the arenas that read it, a dictionary's values:
    /// the reference keeps the node's origin, so that what a consumer learned of a retained node it
    /// knows again in every arena the node is lent to.
    /// </summary>
    /// <param name="source">The arena holding the node, whose memory the result borrows.</param>
    /// <param name="sourceIndex">The node to reference.</param>
    /// <returns>The reference's index in this arena.</returns>
    internal int LendFrom(CanonicalArena source, int sourceIndex)
    {
        int index = ReferenceFrom(source, sourceIndex);
        NoteOrigin(index, source.OriginOf(sourceIndex));
        return index;
    }

    /// <summary>
    /// Re-creates a node and everything under it in this arena as records whose buffers are still
    /// <b>views</b> onto <paramref name="source"/>'s storage. Nothing is copied but the records.
    /// </summary>
    /// <param name="source">The arena holding the node, whose memory the result borrows.</param>
    /// <param name="sourceIndex">The node to reference.</param>
    /// <returns>The reference's index in this arena.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    /// <exception cref="VortexFormatException"><paramref name="sourceIndex"/> is out of range.</exception>
    /// <remarks>
    /// <para>
    /// The result borrows, so the caller owes a lifetime argument -- the same one every other
    /// cross-arena slice already owes. <see cref="CopyFrom"/> materializes bytes because its
    /// callers keep the result past the arena it came from; this one exists for the caller that
    /// does not, and for which materializing is the whole cost.
    /// </para>
    /// <para>
    /// A slice is already a view, so most kinds need nothing of the sort: everything a narrowed
    /// record holds is a <see cref="VortexBuffer"/>, which is a window rather than an owner.
    /// <c>ListView</c> is the exception, because its offsets are absolute into an elements child
    /// named by an arena index, and an index means nothing in another arena. The child therefore
    /// has to exist here -- but existing is a record, not a copy of its bytes, and copying the
    /// bytes would charge every batch of a large list chunk for the whole child.
    /// </para>
    /// </remarks>
    internal int ReferenceFrom(CanonicalArena source, int sourceIndex)
    {
        ArgumentNullException.ThrowIfNull(source);
        if ((uint)sourceIndex >= (uint)source._recordCount)
        {
            ArraysThrow.CanonicalIndex(sourceIndex, source._recordCount);
        }

        // By value up front, for CopyFrom's reason: the recursive calls append to this arena and
        // may resize `_records`.
        CanonicalRecord src = source._records[sourceIndex];

        // Values put back already are lent as they were put back.
        if (src.Kind == CanonicalKind.Shredded && src.Materialized >= 0)
        {
            return ReferenceFrom(source, src.Materialized);
        }

        Validity validity = src.Validity;
        if (validity.Kind == ValidityKind.Bitmap)
        {
            validity = Validity.Bitmap(ReferenceFrom(source, validity.CanonicalNodeIndex));
        }

        int childCount = src.ChildCount;
        int childStart = ReserveChildren(childCount);
        for (int i = 0; i < childCount; i++)
        {
            int child = ReferenceFrom(source, source._children[src.ChildStart + i]);

            // The field is re-read after the recursion on purpose: a deeper copy may have grown
            // the child array, and `Array.Resize` leaves the old one behind.
            _children[childStart + i] = child;
        }

        CanonicalRecord copy = src;
        copy.Validity = validity;
        copy.ChildStart = childCount > 0 ? childStart : -1;
        copy.ChildCount = childCount;
        copy.DataBufferStart = -1;
        copy.DataBufferCount = 0;

        int index = Commit(ref copy);

        if (src.DataBufferCount > 0)
        {
            _records[index].DataBufferStart = _dataBufferCount;
            _records[index].DataBufferCount = src.DataBufferCount;
            for (int i = 0; i < src.DataBufferCount; i++)
            {
                AddDataBuffer(source._dataBuffers[src.DataBufferStart + i]);
            }
        }

        // Values not put back together are lent with what took their rows, told beside the node here as it is there. An
        // arena that keeps no such thing has them put back at once: they could not be later.
        if (src.Kind == CanonicalKind.Shredded && source.TryTaken(sourceIndex, out ITakenRows? rows, out int first) && rows is not null
            && !NoteTaken(index, rows, first))
        {
            return MaterializeShredded(index, rows, first);
        }

        return index;
    }

    /// <summary>
    /// Copies a node and everything under it out of <paramref name="source"/> and into this arena,
    /// materializing every byte so the result outlives the arena it came from.
    /// </summary>
    /// <param name="source">The arena holding the node. May be this one.</param>
    /// <param name="sourceIndex">The node to copy.</param>
    /// <returns>The copy's index in this arena.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    /// <exception cref="VortexFormatException"><paramref name="sourceIndex"/> is out of range.</exception>
    /// <remarks>
    /// <para>
    /// The point is the bytes, not the record. A <see cref="CanonicalRecord"/> is mostly indices
    /// and <see cref="VortexBuffer"/> views, and a view is a window onto memory this arena's
    /// <see cref="Reset"/> hands back to the pool. Copying the record alone would produce something
    /// that reads correctly until the next batch refills the storage underneath it and then reads
    /// live, plausible, wrong data, which <c>ArenaLifetimeTests</c> demonstrates.
    /// </para>
    /// <para>
    /// Several unrelated needs come down to this one function: a dictionary shared across chunks
    /// must keep its entries past the batch that first saw them, a concatenation cannot coalesce
    /// chunks across arenas without it, and a chunk larger than a batch would otherwise be decoded
    /// once per batch because the decoded node cannot be kept. None of them is about dictionaries,
    /// concatenation or scanning: all are about lifetime.
    /// </para>
    /// <para>
    /// Recursive, over the schema rather than over the rows - depth is the nesting of the dtype, so
    /// a struct of lists of structs recurses three times whatever its row count.
    /// </para>
    /// <para>
    /// Internal until a consumer justifies the shape. <see cref="CanonicalArena"/> is public and a
    /// caller building batches could plausibly want this, but each of the needs above could want a
    /// different signature - a subtree, a row range, a retained handle - and publishing before one
    /// of them exists is how an interface becomes permanent by accident.
    /// </para>
    /// </remarks>
    /// <param name="shareRepeats">
    /// Whether a text whose view names the bytes the buffered view before it names views the copy made for that one
    /// (<see cref="CompactVarBinView"/>). The copy then holds fewer bytes than its rows name, and only a reader that sizes
    /// it by what its rows name, never by its buffers, takes it: a merge's runs waiting in its writer
    /// (<c>VortexFileWriter.Stage</c>), whose rows the writer copies again, each row's bytes, before an encoder sizes them.
    /// </param>
    /// <param name="viewRepeats">
    /// Whether such a text, its bytes copied again all the same, views the copy made for the one before, when
    /// <paramref name="shareRepeats"/> is not: the copy holds the bytes its rows name, as encoders size it, and the rows of a
    /// value repeated have equal views, which a search for runs passes over whole. The columns a writer gathers.
    /// </param>
    /// <param name="placeRows">
    /// Rows the copy and those placed after it in this arena are expected to come to, or 0: each primitive leaf's values go
    /// end to end with those copied before them at the same leaf (<see cref="Place"/>), in a run sized for this many rows,
    /// so that a concatenation of the copies borrows them whole rather than copy them again. A writer's transit, whose
    /// rows wait for their chunk.
    /// </param>
    internal int CopyFrom(CanonicalArena source, int sourceIndex, bool shareRepeats = false, bool viewRepeats = false, int placeRows = 0) =>
        CopyNode(source, sourceIndex, shareRepeats, viewRepeats, placeRows, placeRows > 0 ? 1 : 0);

    /// <summary><see cref="CopyFrom"/> of one node, its path from the root copied <paramref name="path"/>: 0 places nothing.</summary>
    private int CopyNode(CanonicalArena source, int sourceIndex, bool shareRepeats, bool viewRepeats, int placeRows, int path)
    {
        ArgumentNullException.ThrowIfNull(source);
        if ((uint)sourceIndex >= (uint)source._recordCount)
        {
            ArraysThrow.CanonicalIndex(sourceIndex, source._recordCount);
        }

        // Read by value up front. The recursive calls below append to this arena, which may resize
        // `_records`, and holding a `ref` into the array across that would be a use-after-move when
        // source and destination are the same arena.
        CanonicalRecord src = source._records[sourceIndex];

        // Values not put back are put back here, never in the source, which its readers only read, and copied from that:
        // a copy outlives what its source names.
        if (src.Kind == CanonicalKind.Shredded)
        {
            return CopyNode(this, Decoded(ReferenceFrom(source, sourceIndex)), shareRepeats, viewRepeats, placeRows, path);
        }

        // Validity first: its bitmap is a node like any other, and the copy must name the new index. Its bits are never
        // placed: a concatenation joins them a bit at a time whatever lies where.
        Validity validity = src.Validity;
        if (validity.Kind == ValidityKind.Bitmap)
        {
            validity = Validity.Bitmap(CopyNode(source, validity.CanonicalNodeIndex, shareRepeats, viewRepeats, 0, 0));
        }

        // A VarBinView is copied compact, and that is not an optimization but the difference
        // between linear and quadratic. A slice of a VarBinView keeps its data buffers whole --
        // rightly, because a slice is a view, and that is what lets the string encodings scan at
        // full speed. Copying such a slice buffer by buffer would therefore materialize every byte
        // of the array it was cut from, and the writer's carried remainder, re-copied once per
        // block, would drag the whole heap of every block already emitted along with it.
        if (src.Kind == CanonicalKind.VarBinView)
        {
            return CompactVarBinView(source, in src, validity, shareRepeats, viewRepeats);
        }

        // Children next, gathered before anything is committed so the block stays contiguous: a
        // child's own copy appends records, and interleaving those with this node's child slots
        // would scatter them.
        int childCount = src.ChildCount;
        int childStart = ReserveChildren(childCount);
        for (int i = 0; i < childCount; i++)
        {
            // A child's path follows from its parent's and its place: the same leaf of every copy of rows of one schema.
            int childPath = path == 0 ? 0 : (unchecked((path * 31) + i + 1) | int.MinValue);
            int child = CopyNode(source, source._children[src.ChildStart + i], shareRepeats, viewRepeats, placeRows, childPath);
            _children[childStart + i] = child;
        }

        bool places = path != 0 && src.Kind == CanonicalKind.Primitive && src.BufferA.Length > 0;
        CanonicalRecord copy = src;
        copy.Validity = validity;
        copy.BufferA = places ? Place(path, src.PType.ByteWidth(), src.BufferA, placeRows) : CopyBuffer(src.BufferA);
        copy.BufferB = CopyBuffer(src.BufferB);
        copy.ChildStart = childCount > 0 ? childStart : -1;
        copy.ChildCount = childCount;
        copy.DataBufferStart = -1;
        copy.DataBufferCount = 0;

        int index = Commit(ref copy);
        if (places)
        {
            (_placed ??= []).Add(((long)index << 32) | (uint)path);
        }

        if (src.DataBufferCount > 0)
        {
            _records[index].DataBufferStart = _dataBufferCount;
            _records[index].DataBufferCount = src.DataBufferCount;
            for (int i = 0; i < src.DataBufferCount; i++)
            {
                AddDataBuffer(CopyBuffer(source._dataBuffers[src.DataBufferStart + i]));
            }
        }

        return index;
    }

    /// <summary>Bytes past the values <see cref="CompactVarBinView"/> may write over: one block of its gather.</summary>
    private const int GatherSlack = 32;

    /// <summary>
    /// The <see cref="CanonicalKind.VarBinView"/> arm of <see cref="CopyFrom"/>: the views travel,
    /// and of the data buffers only the bytes those views actually name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The result holds one data buffer, in row order, and every buffered view points at it. That
    /// is a gather -- one memcpy per non-inline row -- against a copy of whole buffers, so it is
    /// cheaper exactly when the node is a window and never more than a constant factor dearer when
    /// it is not. An inline view carries its bytes inside the view and costs nothing here, which is
    /// the common case for short strings.
    /// </para>
    /// <para>
    /// The cost of the gather falls on the writer's transit copy of the rows, and it is the per-row
    /// copy rather than the bytes: moving the same bytes as one memcpy out of a contiguous heap,
    /// with four bytes of offset a row instead of sixteen of view, is a fraction of the price, and
    /// a column whose views are nearly all inline pays neither.
    /// </para>
    /// <para>
    /// The bounds are checked on every buffered view, for
    /// <see cref="Decoders.Canonical.CanonicalConcat"/>'s reason: these views may have been rebased
    /// by a concatenation since the decoder validated them, and a copy is not a place to start
    /// trusting them.
    /// </para>
    /// </remarks>
    private int CompactVarBinView(CanonicalArena source, in CanonicalRecord src, Validity validity, bool shareRepeats, bool viewRepeats)
    {
        const int ViewSize = Decoders.Canonical.CanonicalSupport.ViewSize;
        const uint MaxInline = Decoders.Canonical.CanonicalSupport.MaxInlineViewLength;

        int rows = src.Length;
        int viewBytes = rows * ViewSize;

        // Sized before anything is written: one pass to learn how many bytes the rows name, so the
        // gather below writes into a buffer it never has to grow.
        (long referenced, int lastBuffered) = GatheredBytes(src.BufferA.Span, rows, shareRepeats);

        // Rows that name more bytes than the source's buffers hold, a column a dictionary decoded, its rows naming its few
        // values in any order, are copied with those buffers whole: gathered, a batch of 65 536 rows over a dictionary of a
        // thousand values of a kibibyte copied 64 MiB of a 1 MiB heap. The gather keeps a window from dragging a heap
        // larger than what it names; the copies that share or view repeats gather as they always did.
        if (!shareRepeats && !viewRepeats && referenced > 0)
        {
            long held = 0;
            for (int b = 0; b < src.DataBufferCount; b++)
            {
                held += source._dataBuffers[src.DataBufferStart + b].Length;
            }

            if (held < referenced)
            {
                return CopyVarBinViewWhole(source, in src, validity);
            }
        }

        // Past it, a checked cast threw an OverflowException, which no reader's contract names.
        if (referenced > Array.MaxLength - GatherSlack)
        {
            ArraysThrow.Format(
                $"The {rows} rows of a text column name {referenced} bytes, past the {Array.MaxLength - GatherSlack} one buffer of a copy holds.");
        }

        // The views start on a boundary of their own size, as a decoder puts them, whatever the
        // slab holds before them: see CopyBuffer.
        VortexBuffer views = VortexBuffer.Empty;
        Span<byte> writable = default;
        if (rows > 0)
        {
            views = AllocateUninitialized(viewBytes, ViewSize, out writable);
            src.BufferA.Span[..viewBytes].CopyTo(writable);
        }

        // The gather copies whole blocks and writes past a value into the room the next one takes,
        // so the buffer has a block of slack past the bytes it keeps.
        Span<byte> into = default;
        VortexBuffer data = referenced == 0
            ? VortexBuffer.Empty
            : AllocateUninitialized(checked((int)referenced + GatherSlack), 1, out into).Slice(0, (int)referenced);
        bool wide = Vector256.IsHardwareAccelerated;

        // The gather ends with the last buffered row: every view past it is inline, and a column of
        // short strings has no buffered row at all. Sharing repeats, a view that names the bytes the
        // buffered view before it names views the copy made for that one: a series' rows repeat their
        // attributes, which a reassembled input views once, and each copy of the merge's runs copied
        // them again row by row, its comparisons downstream reading them whole where the same address
        // ends one. A value that names other bytes but is the one copied last, as long, beginning alike and equal byte for
        // byte, views that copy as well: a consolidation's series holds a row of each input in turn, each viewing its own
        // input's bytes, and the take of the block's variant compared every row's value whole with the row before's.
        // Viewing repeats, a view that names the bytes the one before names views that copy too, its own bytes copied all
        // the same.
        Span<uint> words = MemoryMarshal.Cast<byte, uint>(writable);
        int at = 0;
        uint lastSize = 0;
        uint lastIndex = uint.MaxValue;
        uint lastOffset = 0;
        uint lastPrefix = 0;
        int lastAt = 0;
        bool repeats = shareRepeats || viewRepeats;
        for (int j = 0; j <= lastBuffered && (shareRepeats || at < referenced); j++)
        {
            int w = j * 4;
            uint size = words[w];
            if (size <= MaxInline)
            {
                continue;
            }

            bool repeat = repeats && size == lastSize && words[w + 2] == lastIndex && words[w + 3] == lastOffset;
            if (repeat && shareRepeats)
            {
                words[w + 2] = 0;
                words[w + 3] = (uint)lastAt;
                continue;
            }

            uint index = words[w + 2];
            if (index >= (uint)src.DataBufferCount)
            {
                ArraysThrow.Format(
                    $"Row {j} references data buffer {index}; the node has {src.DataBufferCount}.");
            }

            ReadOnlySpan<byte> from = source._dataBuffers[src.DataBufferStart + (int)index].Span;
            uint offset = words[w + 3];
            if ((ulong)offset + size > (ulong)from.Length)
            {
                ArraysThrow.Format(
                    $"Row {j} names bytes {offset}..{offset + size} of a {from.Length}-byte buffer.");
            }

            if (shareRepeats && size == lastSize && words[w + 1] == lastPrefix
                && from.Slice((int)offset, (int)size).SequenceEqual(into.Slice(lastAt, (int)size)))
            {
                lastIndex = index;
                lastOffset = offset;
                words[w + 2] = 0;
                words[w + 3] = (uint)lastAt;
                continue;
            }

            if (!repeat)
            {
                lastSize = size;
                lastIndex = index;
                lastOffset = offset;
                lastPrefix = words[w + 1];
                lastAt = at;
            }

            // A value a block of its buffer's bytes can be read past is copied in whole blocks, no
            // call; one near its buffer's end takes the exact copy.
            if ((ulong)offset + size + GatherSlack <= (ulong)from.Length)
            {
                ref byte source0 = ref Unsafe.Add(ref MemoryMarshal.GetReference(from), (nint)offset);
                ref byte target0 = ref Unsafe.Add(ref MemoryMarshal.GetReference(into), at);
                if (wide)
                {
                    for (int k = 0; k < (int)size; k += 32)
                    {
                        Vector256.LoadUnsafe(ref source0, (nuint)k).StoreUnsafe(ref target0, (nuint)k);
                    }
                }
                else
                {
                    for (int k = 0; k < (int)size; k += 16)
                    {
                        Vector128.LoadUnsafe(ref source0, (nuint)k).StoreUnsafe(ref target0, (nuint)k);
                    }
                }
            }
            else
            {
                from.Slice((int)offset, (int)size).CopyTo(into[at..]);
            }

            words[w + 2] = 0;
            words[w + 3] = (uint)(repeat ? lastAt : at);
            at += (int)size;
        }

        // The repeats found equal by their bytes left room the sizing counted.
        if (at < referenced)
        {
            data = data.Slice(0, at);
        }

        Materialized(viewBytes + at);

        CanonicalRecord copy = New(CanonicalKind.VarBinView, src.DType, rows, validity);
        copy.BufferA = views;
        copy.PaddedViews = src.PaddedViews;
        int index2 = Commit(ref copy);
        if (at > 0)
        {
            _records[index2].DataBufferStart = _dataBufferCount;
            _records[index2].DataBufferCount = 1;
            AddDataBuffer(data);
        }

        return index2;
    }

    /// <summary>
    /// A copy of the view column <paramref name="src"/> with its data buffers whole, each view naming what it named: for rows
    /// that name more bytes than the buffers hold. Every buffered view is checked against its buffer first, as the gather
    /// checks it, for <see cref="Decoders.Canonical.CanonicalConcat"/>'s reason.
    /// </summary>
    private int CopyVarBinViewWhole(CanonicalArena source, in CanonicalRecord src, Validity validity)
    {
        const int ViewSize = Decoders.Canonical.CanonicalSupport.ViewSize;
        const uint MaxInline = Decoders.Canonical.CanonicalSupport.MaxInlineViewLength;

        int rows = src.Length;
        int viewBytes = rows * ViewSize;
        ReadOnlySpan<byte> sourceViews = src.BufferA.Span[..viewBytes];
        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(sourceViews);
        for (int j = 0; j < rows; j++)
        {
            int w = j * 4;
            uint size = words[w];
            if (size <= MaxInline)
            {
                continue;
            }

            uint index = words[w + 2];
            if (index >= (uint)src.DataBufferCount)
            {
                ArraysThrow.Format($"Row {j} references data buffer {index}; the node has {src.DataBufferCount}.");
            }

            int length = source._dataBuffers[src.DataBufferStart + (int)index].Length;
            if ((ulong)words[w + 3] + size > (ulong)length)
            {
                ArraysThrow.Format($"Row {j} names bytes {words[w + 3]}..{words[w + 3] + size} of a {length}-byte buffer.");
            }
        }

        VortexBuffer views = VortexBuffer.Empty;
        if (rows > 0)
        {
            views = AllocateUninitialized(viewBytes, ViewSize, out Span<byte> writable);
            sourceViews.CopyTo(writable);
        }

        // The buffers copied before the record takes its run of them, which they are added in.
        int buffers = src.DataBufferCount;
        long copied = viewBytes;
        CanonicalRecord copy = New(CanonicalKind.VarBinView, src.DType, rows, validity);
        copy.BufferA = views;
        copy.PaddedViews = src.PaddedViews;
        int index2 = Commit(ref copy);
        _records[index2].DataBufferStart = _dataBufferCount;
        _records[index2].DataBufferCount = buffers;
        for (int b = 0; b < buffers; b++)
        {
            VortexBuffer from = source._dataBuffers[src.DataBufferStart + b];
            VortexBuffer to = VortexBuffer.Empty;
            if (from.Length > 0)
            {
                // A block of slack past the bytes, as the gather leaves one.
                to = AllocateUninitialized(from.Length + GatherSlack, 1, out Span<byte> into).Slice(0, from.Length);
                from.Span.CopyTo(into);
            }

            AddDataBuffer(to);
            copied += from.Length;
        }

        Materialized(copied);
        return index2;
    }

    /// <summary>
    /// Bytes <see cref="CopyFrom"/> has materialized, across every scan in the process.
    /// </summary>
    /// <remarks>
    /// Internal and diagnostic: the quantity that catches a per-batch copy is exact and
    /// machine-independent, where the timing that catches it needs a million rows and a quiet
    /// machine. A cross-arena window is supposed to cost records and nothing else; this is what lets
    /// a test assert that rather than hope it. Counted only while a test listens
    /// (<see cref="CountMaterialized"/>): written by every lane at each copy, its line of cache was
    /// shared by all of them for an observation no one made.
    /// </remarks>
    internal static long BytesMaterialized;

    // The tests that listen to BytesMaterialized now: a plain read where a copy is made, which no lane writes.
    private static int s_materializedListeners;

    /// <summary>Whether <see cref="BytesMaterialized"/> is counted: a test listens.</summary>
    internal static bool CountsMaterialized => s_materializedListeners > 0;

    /// <summary>Counts <see cref="BytesMaterialized"/> until the scope ends, for a test.</summary>
    internal static Listening CountMaterialized()
    {
        System.Threading.Interlocked.Increment(ref s_materializedListeners);
        return new Listening(static () => System.Threading.Interlocked.Decrement(ref s_materializedListeners));
    }

    /// <summary>A test's listening to a diagnostic count, which stops when it is disposed.</summary>
    internal sealed class Listening(Action stop) : IDisposable
    {
        private Action? _stop = stop;

        public void Dispose() => System.Threading.Interlocked.Exchange(ref _stop, null)?.Invoke();
    }

    /// <summary>Adds <paramref name="bytes"/> to <see cref="BytesMaterialized"/> while a test listens.</summary>
    internal static void Materialized(long bytes)
    {
        if (CountsMaterialized)
        {
            Atomic.Add(ref BytesMaterialized, bytes);
        }
    }

    /// <summary>Materializes one buffer's bytes into storage this arena owns.</summary>
    /// <remarks>
    /// <para>
    /// An empty buffer copies to an empty buffer rather than to a zero-length allocation: renting a
    /// block to hold nothing would charge every copy of a non-nullable column for a validity buffer
    /// that does not exist.
    /// </para>
    /// <para>
    /// The copy starts on the strictest boundary a reader asks of any buffer, as a decoder's own
    /// buffers do, because a copy knows bytes and not the width they are read at. The small blocks
    /// of an arena are carved from one slab end to end, so a copy that asked for no alignment would
    /// start where the buffer before it ended: behind 32-bit values over an odd number of rows,
    /// 64-bit values would sit four bytes off their boundary. The padding is a few bytes of a slab
    /// per buffer, and a buffer too large for the slab has a block of its own, aligned already.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Copies <paramref name="source"/>, the values of a primitive leaf of <paramref name="width"/> bytes a value, into the
    /// run of leaf <paramref name="path"/>, after the values placed there before, and returns where they lie.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A run is a block of its own, sized for <paramref name="rows"/> rows at first. Each placement starts at the next
    /// boundary of <see cref="Decoders.Canonical.CanonicalSupport.MaxRequiredAlignment"/>, as a copied buffer does, so a
    /// copy is aligned as <see cref="CopyBuffer"/> aligns one; values of a whole block, a multiple of that, leave no gap,
    /// and the next copy starts where they end. A concatenation then finds the copies end to end and borrows them as one
    /// buffer (<c>CanonicalConcat.TryBorrowRun</c>).
    /// </para>
    /// <para>
    /// A run too small for the values is moved into one twice as large, or as large as they need, and every node placed
    /// in it before repointed there: the copies stay end to end, at the price of copying what the run held once more, at
    /// most as many bytes again as the run ends up holding. The run moved stays the arena's until it is reset, so a node
    /// that viewed it, a slice of a node placed there, still reads the same bytes.
    /// </para>
    /// <para>
    /// The rows of a table written in one call, fewer than a chunk, were copied as each block waited, then again into one
    /// buffer as the chunk went out: 16 % of the write of a table of wide integers went to the two copies, against 8 % to
    /// the one the writer made before its rows were taken a block at a time (2026-12-06).
    /// </para>
    /// </remarks>
    private VortexBuffer Place(int path, int width, VortexBuffer source, int rows)
    {
        const int Align = Decoders.Canonical.CanonicalSupport.MaxRequiredAlignment;
        int bytes = source.Length;
        _runs ??= [];
        ref ValueRun run = ref CollectionsMarshal.GetValueRefOrAddDefault(_runs, path, out bool exists);
        int at = (run.Used + Align - 1) & -Align;
        if (!exists || run.Width != width || (long)at + bytes > run.Buffer.Length)
        {
            bool keeps = exists && run.Width == width && run.Used > 0;
            long wanted = Math.Max((long)rows * width, (keeps ? at : 0) + (long)bytes);
            if (keeps)
            {
                wanted = Math.Max(wanted, 2L * run.Buffer.Length);
            }

            Renew(ref run, path, width, (int)Math.Min(wanted, Array.MaxLength), keeps);
            at = (run.Used + Align - 1) & -Align;
        }

        Materialized(bytes);
        source.Span.CopyTo(Writable(run.Buffer).Slice(at, bytes));
        run.Used = at + bytes;
        return run.Buffer.Slice(at, bytes);
    }

    /// <summary>
    /// Gives leaf <paramref name="path"/> a run of <paramref name="capacity"/> bytes of <paramref name="width"/>-byte values:
    /// what it held moved there, and the nodes placed there repointed, when <paramref name="keeps"/>; empty otherwise.
    /// </summary>
    private void Renew(ref ValueRun run, int path, int width, int capacity, bool keeps)
    {
        VortexBuffer grown = AllocateUninitialized(
            capacity, Decoders.Canonical.CanonicalSupport.MaxRequiredAlignment, out Span<byte> writable);
        if (keeps)
        {
            run.Buffer.Span[..run.Used].CopyTo(writable);
            ref byte from = ref MemoryMarshal.GetReference(run.Buffer.Span);
            foreach (long placed in _placed!)
            {
                if ((int)placed != path)
                {
                    continue;
                }

                // Only what lies in the run moved: a run of the same path left behind when its width changed is not.
                ref CanonicalRecord record = ref RecordRefMutable((int)(placed >> 32));
                long offset = Unsafe.ByteOffset(ref from, ref MemoryMarshal.GetReference(record.BufferA.Span));
                if (offset >= 0 && offset + record.BufferA.Length <= run.Used)
                {
                    record.BufferA = grown.Slice((int)offset, record.BufferA.Length);
                }
            }
        }

        run = new ValueRun(grown, width, keeps ? run.Used : 0);
    }

    /// <summary>The bytes of <paramref name="buffer"/>, a block this arena rented, writable.</summary>
    private static Span<byte> Writable(VortexBuffer buffer) =>
        MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(buffer.Span), buffer.Length);

    /// <summary>A leaf's run: its block, the width of its values, and the bytes placed in it so far.</summary>
    private struct ValueRun(VortexBuffer buffer, int width, int used)
    {
        internal VortexBuffer Buffer = buffer;
        internal int Width = width;
        internal int Used = used;
    }

    private VortexBuffer CopyBuffer(VortexBuffer source)
    {
        if (source.Length == 0)
        {
            return VortexBuffer.Empty;
        }

        // Uninitialized because the copy below writes every byte of it, which is the only thing
        // that makes skipping the zero-fill safe.
        Materialized(source.Length);
        VortexBuffer copy = AllocateUninitialized(
            source.Length, Decoders.Canonical.CanonicalSupport.MaxRequiredAlignment, out Span<byte> destination);
        source.Span.CopyTo(destination);
        return copy;
    }

    private int Commit(ref CanonicalRecord record)
    {
        if (_recordCount == _records.Length)
        {
            Array.Resize(ref _records, Grow(_records.Length));
        }

        // A record enters this arena without a memo, whoever built it. `Materialized` names a node
        // by index, and an index means nothing outside the arena that issued it -- so a record
        // arriving from `ReferenceFrom` or `CopyFrom`, which copy the struct wholesale and then fix
        // up the other arena-local fields, would carry a pointer into a numbering this arena does
        // not share: a stale twin returned from the memo hands a consumer a node from the other
        // arena entirely. Resetting here rather than at the two copy sites makes the invariant hold
        // for a third one nobody has written yet; it costs one store, and no caller commits a
        // record with a live memo anyway, since the memo is written through `RecordRefMutable`
        // after the commit that issued the index.
        //
        // The words ArenaWords builds are not part of the record, so a copy cannot carry them: they
        // view a block the issuing arena rented, and a copy that kept them would read that arena's
        // next batch.
        record.Materialized = -1;

        int index = _recordCount;
        _records[index] = record;
        _recordCount = index + 1;
        return index;
    }
}

/// <summary>
/// A node of a published retained chunk, which the nodes lent from it view whatever arenas and
/// batches they pass through: two nodes of the same origin hold the same values.
/// </summary>
/// <param name="Generation">The publication, from <see cref="RetainingArena.Seal"/>.</param>
/// <param name="Node">The node's index in the arena published.</param>
/// <remarks>The default names no node, so it never shows two nodes to be the same.</remarks>
internal readonly record struct CanonicalOrigin(long Generation, int Node)
{
    /// <summary>Whether this names a node.</summary>
    internal bool IsKnown => Generation != 0;
}

/// <summary>One decoded node, flattened. Never public: <see cref="CanonicalNode"/> is the view.</summary>
[StructLayout(LayoutKind.Auto)]
internal struct CanonicalRecord
{
    internal DType DType;
    internal Validity Validity;
    internal VortexBuffer BufferA;
    internal VortexBuffer BufferB;
    internal int Length;
    internal int BitOffset;
    internal int ChildStart;
    internal int ChildCount;
    internal int DataBufferStart;
    internal int DataBufferCount;
    internal uint FixedSize;

    /// <summary>
    /// For a <see cref="CanonicalKind.VarBinView"/>: whether this library's kernels wrote its views, every
    /// inline value zero past its bytes, so that a view of twelve bytes or fewer is a short text key's word
    /// as it lies; false for views read as they came, whose padding nothing promises.
    /// </summary>
    internal bool PaddedViews;

    /// <summary>
    /// For a <see cref="CanonicalKind.VarBinView"/>: whether its data buffers keep the bytes of a run of rows of one value
    /// once, its rows' views naming the same bytes, so that an encoder sizes it by the data bytes it stands for
    /// (<see cref="SharedDataBytes"/>), those of the buffers it held before it shared them, and writes the same bytes. A
    /// window of it, or a filter, stands for the same bytes, as it kept those buffers whole; a concatenation, for its
    /// chunks'.
    /// </summary>
    internal bool SharesBytes;

    /// <summary>The data bytes a <see cref="CanonicalKind.VarBinView"/> that <see cref="SharesBytes"/> stands for, kept where a constant keeps its element's size.</summary>
    internal uint SharedDataBytes
    {
        readonly get => FixedSize;
        set => FixedSize = value;
    }

    /// <summary>
    /// For a <see cref="CanonicalKind.Constant"/>, <see cref="CanonicalKind.Dictionary"/> or
    /// <see cref="CanonicalKind.RunEnd"/> node: the materialized twin, once someone has asked for a
    /// contiguous span. -1 until then.
    /// </summary>
    internal int Materialized;

    internal CanonicalKind Kind;
    internal PType PType;
    internal PType SizePType;
    internal DecimalStorageType Storage;
    internal byte Precision;
    internal sbyte Scale;
}
