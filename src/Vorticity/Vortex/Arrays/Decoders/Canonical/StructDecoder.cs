using System;
using System.Diagnostics;
using Vorticity.Arrays.Metadata;
using Vorticity.Types;

namespace Vorticity.Arrays.Decoders.Canonical;

/// <summary>
/// Decodes <c>vortex.struct</c>: one canonical child per field, with the validity child before
/// them. It is the only encoding that puts validity first, so the shared helper, which is written
/// around a trailing validity child, cannot be used here and the collapse of a constant validity
/// to an all-valid or all-invalid kind is repeated explicitly instead of inherited.
/// </summary>
internal sealed class StructDecoder : ArrayDecoder
{
    /// <summary>The wire id, UTF-8.</summary>
    public const string Id = "vortex.struct";

    private const int StackFields = 32;

    /// <summary>The shared, stateless instance.</summary>
    public static readonly StructDecoder Instance = new StructDecoder();

    private StructDecoder()
    {
    }

    /// <inheritdoc/>
    public override ReadOnlySpan<byte> IdUtf8 => "vortex.struct"u8;

    /// <inheritdoc/>
    public override ArrayEncodingId EncodingId => ArrayEncodingId.Struct;

    /// <inheritdoc/>
    public override int Decode(ArrayDecodeContext context, in ArrayNode node, DType dtype, int length)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, 0, length, [], ChildRows.Whole);
    }

    /// <summary>Every child of the node decodes a range, the validity child included.</summary>
    /// <inheritdoc/>
    public override bool DecodesRange(ArrayDecodeContext context, in ArrayNode node)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.ChildrenDecodeRange(in node);
    }

    /// <summary>No child of the node materializes anything, the validity child included.</summary>
    /// <inheritdoc/>
    public override bool MaterializesNothing(ArrayDecodeContext context, in ArrayNode node, DType dtype)
    {
        ArgumentNullException.ThrowIfNull(context);
        int fieldCount = dtype.FieldCount;
        int fieldBase = node.ChildCount - fieldCount;
        if (fieldBase is not (0 or 1) || (fieldBase == 1 && !context.ValidityMaterializesNothing(in node, 0)))
        {
            return false;
        }

        for (int i = 0; i < fieldCount; i++)
        {
            if (!context.ChildMaterializesNothing(in node, fieldBase + i, dtype.GetField(i)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The same range of every field, under the same projection rules as the whole.</summary>
    /// <inheritdoc/>
    public override int DecodeRange(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, start, count, [], ChildRows.Range);
    }

    /// <inheritdoc/>
    public override bool SelectsWithoutFullDecode => true;

    /// <summary>
    /// Where the validity selects and every field does, or some of them and the others can be decoded whole once for every
    /// batch of the chunk (<see cref="ArrayDecodeContext.DecodeWholeChild"/>), which only a reader's scope over the node
    /// allows. A struct whose every field decodes a range, and not every one selects, is left to its ranges, which decode a
    /// few blocks of a field where its whole would be every one.
    /// </summary>
    /// <inheritdoc/>
    public override bool SelectsWithoutFullDecodeOf(ArrayDecodeContext context, in ArrayNode node, DType dtype)
    {
        ArgumentNullException.ThrowIfNull(context);
        int fieldCount = dtype.FieldCount;
        int fieldBase = node.ChildCount - fieldCount;
        if (fieldBase is not (0 or 1) ||
            (fieldBase == 1 && !context.ChildSelectsWithoutFullDecode(in node, 0, context.Types.Bool(Nullability.NonNullable))))
        {
            return false;
        }

        int selecting = 0;
        for (int i = 0; i < fieldCount; i++)
        {
            if (context.ChildSelectsWithoutFullDecode(in node, fieldBase + i, dtype.GetField(i)))
            {
                selecting++;
            }
            else if (!context.SharesWholeChildren)
            {
                return false;
            }
        }

        return selecting == fieldCount || (selecting > 0 && !context.ChildrenDecodeRange(in node));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// What a row costs is its fields' to say, and a field selecting by frame would make a
    /// dictionary over these values pay a frame for each of its entries.
    /// </remarks>
    public override bool SelectsByRow => false;

    /// <summary>
    /// The wanted rows of every field, and of the validity, each selected by its own encoding; a field whose encoding does
    /// not select is decoded whole once for every batch of the chunk, and its wanted rows gathered out of it.
    /// </summary>
    /// <inheritdoc/>
    public override int DecodeSelected(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, ReadOnlySpan<int> wanted)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, 0, wanted.Length, wanted, ChildRows.Selected);
    }

    /// <summary>
    /// Asks which rows of field <paramref name="field"/> hold a value alone when the struct's reader reads its
    /// <paramref name="presence"/>, or lets its node stay encoded when <paramref name="encoded"/> names it.
    /// </summary>
    private static void Grant(ArrayDecodeContext context, ulong encoded, bool presence, int field)
    {
        if (presence)
        {
            context.ReadPresenceInNext();
        }
        else if (field < 64 && ((encoded >> field) & 1) != 0)
        {
            context.KeepEncodingInNext();
        }
    }

    /// <summary>One field's rows as <paramref name="rows"/> asks for them.</summary>
    private static int Field(
        ArrayDecodeContext context, in ArrayNode node, int child, DType type, int length, int start, int count,
        ReadOnlySpan<int> wanted, ChildRows rows)
    {
        if (rows != ChildRows.Selected || context.ChildSelectsWithoutFullDecode(in node, child, type))
        {
            return context.DecodeChildRows(in node, child, type, length, start, count, wanted, rows);
        }

        int whole = context.DecodeWholeChild(in node, child, type, length);
        return Compute.CanonicalFilter.Apply(context.Canonical, whole, wanted);
    }

    private static int Core(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count,
        ReadOnlySpan<int> wanted, ChildRows rows)
    {
        // Read before a child is decoded, which takes the grant over.
        bool presence = context.ReadsPresence && rows != ChildRows.Selected;
        EncodingMetadata.RequireEmpty(node.Metadata, Id);
        ArrayDecodeContext.RequireBufferCount(node.BufferCount, 0, Id);
        CanonicalSupport.RequireKind(dtype, DTypeKind.Struct, Id);

        int fieldCount = dtype.FieldCount;
        int childCount = node.ChildCount;

        // nfields -> no validity child; nfields + 1 -> validity at index 0. Nothing else.
        int fieldBase;
        Validity validity;
        if (childCount == fieldCount)
        {
            fieldBase = 0;
            validity = Validity.FromNullability(dtype.Nullability);
        }
        else if (childCount == fieldCount + 1)
        {
            fieldBase = 1;
            validity = context.DecodeValidityChildRows(in node, 0, length, start, count, wanted, rows);
        }
        else
        {
            ArrayDecodeContext.RequireChildCount(childCount, fieldCount, fieldCount + 1, Id);
            return -1;
        }

        // Taken and cleared in one move, so it applies to this struct and to nothing under it: a
        // nested struct, a dictionary's values, a zone map's row of aggregates all decode through
        // here too, and a projection meant for the top level would name their fields by accident.
        // Read before it is taken: reading allocates nothing, and taking would create the holder on
        // every struct decode of every scan to clear something that was never set.
        Layouts.FieldMask projection = context.Scan.PushedFields;
        if (!projection.IsAll)
        {
            context.Scan.ExchangePushedFields(Layouts.FieldMask.All);
        }

        // The fields whose nodes may stay encoded, taken as the projection is; a decode of every row only, which a
        // dictionary or a run-end node keeps whole.
        ulong encoded = context.Scan.EncodedFields;
        if (encoded != 0)
        {
            context.Scan.ExchangeEncodedFields(0);
            encoded = rows == ChildRows.Whole ? encoded : 0;
        }

        if (Narrows(in projection, fieldCount))
        {
            return Project(context, in node, dtype, length, validity, fieldBase, in projection, start, count, wanted, rows, encoded, presence);
        }

        Span<int> stack = stackalloc int[StackFields];
        Scratch<int> fields = new Scratch<int>(fieldCount, stack);
        try
        {
            Span<int> indices = fields.Span;
            for (int i = 0; i < fieldCount; i++)
            {
                Grant(context, encoded, presence, i);
                indices[i] = Field(context, in node, fieldBase + i, dtype.GetField(i), length, start, count, wanted, rows);
            }

            return context.Canonical.AddStruct(dtype, count, validity, indices);
        }
        finally
        {
            fields.Dispose();
        }
    }

    /// <summary>
    /// Whether this projection drops whole fields of this struct and narrows nothing deeper.
    /// </summary>
    /// <param name="projection">The pushed projection.</param>
    /// <param name="fieldCount">The struct's field count.</param>
    /// <remarks>
    /// A deeper narrowing is declined rather than honoured: it would need this decode to hand the
    /// sub-mask to a child that has no way to take it, and the caller's own narrowing pass does it
    /// correctly already. What is worth taking here is the common case -- whole columns dropped --
    /// which is the one that decodes fifty and keeps one.
    /// </remarks>
    private static bool Narrows(in Layouts.FieldMask projection, int fieldCount)
    {
        if (projection.IsAll || fieldCount == 0)
        {
            return false;
        }

        int selected = projection.SelectedCount(fieldCount);
        for (int s = 0; s < selected; s++)
        {
            if (!projection.SelectedMask(s).IsAll)
            {
                return false;
            }
        }

        return selected < fieldCount;
    }

    /// <summary>Decodes the fields the projection names and no others.</summary>
    /// <param name="context">Per-batch arenas and the decoder table.</param>
    /// <param name="node">The serialized struct node.</param>
    /// <param name="dtype">The struct's full DType.</param>
    /// <param name="length">The row count.</param>
    /// <param name="validity">The struct's validity, already decoded.</param>
    /// <param name="fieldBase">The serialized index of field zero.</param>
    /// <param name="projection">The fields to keep.</param>
    /// <param name="start">The first row of the range, when <paramref name="rows"/> asks for one.</param>
    /// <param name="count">The rows produced: the range's, the selection's, or the whole length.</param>
    /// <param name="wanted">The rows a selection names, when <paramref name="rows"/> asks for them.</param>
    /// <param name="rows">Which rows of the fields are decoded.</param>
    /// <param name="encoded">The fields whose nodes may stay encoded, a bit each (<see cref="ScanContext.EncodedFields"/>).</param>
    /// <param name="presence">Whether the struct's reader reads which rows its fields hold a value in alone.</param>
    /// <returns>The canonical struct, holding only those fields.</returns>
    private static int Project(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, Validity validity,
        int fieldBase, in Layouts.FieldMask projection, int start, int count, ReadOnlySpan<int> wanted, ChildRows rows, ulong encoded, bool presence)
    {
        int selected = projection.SelectedCount(dtype.FieldCount);
        Scratch<int> children = new Scratch<int>(selected, default);
        Scratch<int> names = new Scratch<int>(selected, default);
        Scratch<int> types = new Scratch<int>(selected, default);
        try
        {
            Span<int> childSpan = children.Span;
            Span<int> nameSpan = names.Span;

            // The fields' types as their nodes in the scan's arena.
            Span<int> typeSpan = types.Span;

            for (int s = 0; s < selected; s++)
            {
                int i = projection.SelectedField(s);
                Grant(context, encoded, presence, i);
                int child = Field(context, in node, fieldBase + i, dtype.GetField(i), length, start, count, wanted, rows);
                childSpan[s] = child;
                nameSpan[s] = context.Types.InternName(dtype.GetFieldNameUtf8(i));

                // Imported, not passed through: the field's DType belongs to the file's arena and a
                // struct built here must have children of this one.
                typeSpan[s] = DTypeImport.Into(
                    context.Types, context.Canonical.GetNode(child).DType).NodeIndex;
            }

            context.Scan.FieldsHonoured = true;
            DType narrowed = context.Types.StructOfNodes(nameSpan, typeSpan, dtype.Nullability);
            return context.Canonical.AddStruct(narrowed, count, validity, childSpan);
        }
        finally
        {
            types.Dispose();
            names.Dispose();
            children.Dispose();
        }
    }
}
