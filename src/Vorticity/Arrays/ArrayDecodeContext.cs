using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.File;
using Vorticity.Types;

namespace Vorticity.Arrays;

/// <summary>
/// The per-batch decode facade: arenas, options, the encoding tables, and the two shared rules
/// (child recursion and validity) every decoder is required to route through.
/// </summary>
/// <remarks>
/// A class rather than a ref struct, because the scan holds it across the whole batch and hands it
/// to every decoder. Two invariants live here and nowhere else: the array depth cap, which is
/// charged only on the child-recursion path, and the validity rule, which every decoder that can
/// carry validity calls instead of re-implementing it.
/// </remarks>
internal sealed class ArrayDecodeContext
{
    private readonly ScanContext _scan;
    private int _depth;

    // One-shot grants for the next node dispatched, taken at dispatch into `_here` and cleared,
    // so no child inherits them unless a wrapper passes them on explicitly.
    private Grants _next;
    private Grants _here;

    // Whether the variant of the chunk a flat layout decodes now may give its residual alone; taken by that variant's
    // decoder, so that none below it does, and cleared by the reader after the decode.
    private bool _residualNext;

    internal ArrayDecodeContext(ScanContext scan)
    {
        _scan = scan;
    }

    /// <summary>The scan this context belongs to.</summary>
    public ScanContext Scan => _scan;

    /// <summary>The batch's serialized-node arena.</summary>
    public ArrayNodeArena Nodes => _scan.Nodes;

    /// <summary>The batch's canonical arena.</summary>
    public CanonicalArena Canonical => _scan.Canonical;

    /// <summary>The scan's dtype arena. Derive every DType here; see <see cref="ScanContext.Types"/>.</summary>
    public DTypeArena Types => _scan.Types;

    /// <summary>The batch's scalar store.</summary>
    public ScalarStore Scalars => _scan.Scalars;

    /// <summary>Read-time policy, copied from the file.</summary>
    public VortexReadOptions Options => _scan.Options;

    /// <summary>
    /// Loads an array blob into <see cref="Nodes"/>, using this scan's encoding table.
    /// Convenience for the layout readers, which would otherwise repeat the same three arguments.
    /// </summary>
    /// <param name="segment">The whole array-blob segment.</param>
    /// <exception cref="VortexFormatException">The blob is malformed.</exception>
    public void LoadBlob(VortexBuffer segment)
    {
        _scan.ForgetBlob();
        ArrayBlobReader.Load(_scan.Nodes, segment, _scan.ArrayEncodings);
        _scan.NoteArrayTree();
    }

    /// <summary>
    /// Loads an array blob whose <c>Array</c> FlatBuffer was inlined in the layout's
    /// <c>array_encoding_tree</c> metadata.
    /// </summary>
    /// <param name="arrayTree">The inlined <c>Array</c> FlatBuffer.</param>
    /// <param name="segment">The segment holding the data buffers.</param>
    /// <exception cref="VortexFormatException">The blob is malformed.</exception>
    public void LoadBlob(ReadOnlySpan<byte> arrayTree, VortexBuffer segment)
    {
        _scan.ForgetBlob();
        ArrayBlobReader.Load(_scan.Nodes, arrayTree, segment, _scan.ArrayEncodings);
        _scan.NoteArrayTree();
    }

    /// <summary>
    /// Loads the tree of an array blob none of whose bytes are read yet, each of its buffers bound to nothing: enough to ask
    /// whether it decodes a range of its rows (<see cref="DecodesRange(in ArrayNode)"/>, which reads no buffer) and to plan
    /// which bytes to read, and nothing decodes from it.
    /// </summary>
    /// <param name="arrayTree">The blob's <c>Array</c> FlatBuffer.</param>
    /// <exception cref="VortexFormatException">The tree is malformed.</exception>
    internal void LoadLayout(ReadOnlySpan<byte> arrayTree)
    {
        _scan.ForgetBlob();
        ArrayBlobReader.LoadLayout(_scan.Nodes, arrayTree, _scan.ArrayEncodings);
        _scan.NoteArrayTree();
    }

    /// <summary>
    /// Decodes an array node at the top of a traversal - the root of a blob, or a chunk of one.
    /// Resets the depth budget, so it is not the way to reach a child.
    /// </summary>
    /// <param name="node">The serialized node.</param>
    /// <param name="dtype">The DType this node must produce.</param>
    /// <param name="length">The row count this node must produce.</param>
    /// <returns>The canonical node's index in <see cref="Canonical"/>.</returns>
    /// <exception cref="VortexFormatException">The node violates its encoding's contract.</exception>
    /// <exception cref="VortexUnsupportedException">This build does not decode that encoding.</exception>
    public int Decode(in ArrayNode node, DType dtype, int length) =>
        DecodeRoot(in node, dtype, length, keepEncoding: false);

    /// <summary>Alias for <see cref="Decode"/>, for call sites that read better naming the root.</summary>
    /// <param name="node">The serialized root node.</param>
    /// <param name="dtype">The DType this node must produce.</param>
    /// <param name="length">The row count this node must produce.</param>
    /// <returns>The canonical node's index in <see cref="Canonical"/>.</returns>
    public int DecodeRoot(in ArrayNode node, DType dtype, int length) => Decode(in node, dtype, length);

    /// <summary>
    /// <see cref="Decode"/>, letting the root stay a dictionary or run-end node when
    /// <paramref name="keepEncoding"/> is set.
    /// </summary>
    /// <param name="node">The serialized root node.</param>
    /// <param name="dtype">The DType this node must produce.</param>
    /// <param name="length">The row count this node must produce.</param>
    /// <param name="keepEncoding">Whether the root is a column's own node, delivered to a consumer that reads the encoded form.</param>
    /// <returns>The node's index in <see cref="Canonical"/>.</returns>
    internal int DecodeRoot(in ArrayNode node, DType dtype, int length, bool keepEncoding)
    {
        _depth = 0;
        _next = keepEncoding ? Grants.Encoding : Grants.None;
        return DecodeNode(in node, dtype, length);
    }

    /// <summary>
    /// Whether the decoder now running may publish a dictionary or run-end node instead of the
    /// canonical form. Valid only at the decoder's entry: every child it decodes takes the grant
    /// over, so a decoder reads it before decoding anything.
    /// </summary>
    internal bool KeepsEncoding => (_here & Grants.Encoding) != 0;

    /// <summary>
    /// Passes this decoder's grant to the next node it decodes, for a wrapper whose one child is
    /// the column itself -- an extension's storage.
    /// </summary>
    internal void KeepEncodingInChild() => _next = _here;

    /// <summary>
    /// Grants the next node decoded the encoding, for a struct whose field its consumer reads encoded
    /// (<see cref="ScanContext.EncodedFields"/>).
    /// </summary>
    internal void KeepEncodingInNext() => _next = Grants.Encoding;

    /// <summary>
    /// Whether the decoder now running may publish, in place of its values, a constant that wears their validity
    /// (<see cref="Presence"/>): its consumer reads which rows hold a value and no value. Valid only at the
    /// decoder's entry, as <see cref="KeepsEncoding"/>.
    /// </summary>
    internal bool ReadsPresence => (_here & Grants.Presence) != 0;

    /// <summary>
    /// Asks of the next node decoded which of its rows hold a value alone: of a struct's fields, each as it is asked of the
    /// struct; of a node that does not take the grant, its values, whose validity says as much.
    /// </summary>
    internal void ReadPresenceInNext() => _next = Grants.Presence;

    /// <summary>
    /// Which of the rows <c>[start, start + count)</c> of <paramref name="node"/> hold a value, from its validity child alone,
    /// as a constant wearing it: -1 for a node whose encoding keeps its validity elsewhere, or whose dtype no constant holds.
    /// </summary>
    private int PresenceOf(ArrayDecoder decoder, in ArrayNode node, DType dtype, int length, int start, int count)
    {
        if (count == 0 || !TakesPresence(dtype) || decoder.ValidityChildOf(in node, dtype, length) is not (>= 0 and int child))
        {
            return -1;
        }

        Validity validity = start == 0 && count == length
            ? DecodeValidity(in node, child, dtype.Nullability, length)
            : DecodeValidityRange(in node, child, dtype.Nullability, length, start, count);
        return Presence(dtype, count, validity);
    }

    /// <summary>Whether a constant holds a value of <paramref name="dtype"/>, whose presence a node of it is then read as.</summary>
    internal static bool TakesPresence(DType dtype) =>
        dtype.Kind is DTypeKind.Bool or DTypeKind.Primitive or DTypeKind.Utf8 or DTypeKind.Binary;

    /// <summary>
    /// What a decoder asked which rows hold a value hands back (<see cref="ReadsPresence"/>): a constant of
    /// <paramref name="dtype"/>, its one value of no meaning, wearing <paramref name="validity"/>.
    /// </summary>
    internal int Presence(DType dtype, int count, Validity validity)
    {
        Span<byte> element = stackalloc byte[16];
        element.Clear();
        int width = dtype.Kind switch
        {
            DTypeKind.Bool => 1,
            DTypeKind.Primitive => dtype.PType.ByteWidth(),
            _ => 0,
        };
        return Canonical.AddConstant(dtype, count, validity, element[..width]);
    }

    /// <summary>
    /// Decodes which rows of child <paramref name="childIndex"/> hold a value, every row of it: from its validity where its
    /// encoding says it so, again for each range of the parent, a bitmap being less than the block that would keep it; its
    /// values otherwise, once for all of them (<see cref="DecodeWholeChild"/>).
    /// </summary>
    internal Validity DecodeWholePresence(in ArrayNode node, int childIndex, DType childDType, int childLength)
    {
        ArrayNode child = node.GetChild(childIndex);
        int decoded;
        if (TakesPresence(childDType) && ArrayDecoderTable.Require(_scan, child.Encoding, child.EncodingSpecIndex).ReadsPresence(in child, childDType, childLength))
        {
            ReadPresenceInNext();
            decoded = DecodeChild(in node, childIndex, childDType, childLength);
        }
        else
        {
            decoded = DecodeWholeChild(in node, childIndex, childDType, childLength);
        }

        CanonicalNode held = Canonical.GetNode(decoded);
        if (held.Length != childLength)
        {
            ArraysThrow.Format($"A child of {held.Length} rows was decoded where {childLength} were declared.");
        }

        return held.Validity;
    }

    /// <summary>What a parent lets the next node it decodes hand back in place of its canonical form.</summary>
    [Flags]
    private enum Grants : byte
    {
        None = 0,

        /// <summary>The encoded form, of a dictionary or of runs.</summary>
        Encoding = 1,

        /// <summary>Which rows hold a value, and no value.</summary>
        Presence = 2,
    }

    /// <summary>
    /// Decodes only <paramref name="wanted"/> rows of a root node. Resets the depth budget.
    /// </summary>
    /// <param name="node">The serialized root node.</param>
    /// <param name="dtype">The DType this node must produce.</param>
    /// <param name="length">The row count the node would produce, which bounds the indices.</param>
    /// <param name="wanted">Row indices, strictly ascending, all in <c>[0, length)</c>.</param>
    /// <returns>The canonical node's index, holding <c>wanted.Length</c> rows.</returns>
    public int DecodeRootSelected(
        in ArrayNode node, DType dtype, int length, ReadOnlySpan<int> wanted) =>
        DecodeRootSelected(in node, dtype, length, wanted, keepEncoding: false);

    /// <summary>
    /// The selective root decode, letting the root stay encoded when
    /// <paramref name="keepEncoding"/> is set.
    /// </summary>
    /// <param name="node">The serialized root node.</param>
    /// <param name="dtype">The DType this node must produce.</param>
    /// <param name="length">The row count the node would produce, which bounds the indices.</param>
    /// <param name="wanted">Row indices, strictly ascending, all in <c>[0, length)</c>.</param>
    /// <param name="keepEncoding">Whether the root is a column's own node, delivered encoded.</param>
    /// <returns>The node's index, holding <c>wanted.Length</c> rows.</returns>
    internal int DecodeRootSelected(
        in ArrayNode node, DType dtype, int length, ReadOnlySpan<int> wanted, bool keepEncoding)
    {
        _depth = 0;
        _next = keepEncoding ? Grants.Encoding : Grants.None;
        return DecodeNodeSelected(in node, dtype, length, wanted);
    }

    /// <summary>
    /// Decodes only <paramref name="wanted"/> rows of child <paramref name="childIndex"/>. The
    /// selective counterpart of <see cref="DecodeChild"/>, and the only way a specialized decoder
    /// may push a selection into a child.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">Which child.</param>
    /// <param name="childDType">The DType the child must produce.</param>
    /// <param name="childLength">The row count the child would produce.</param>
    /// <param name="wanted">Row indices into the child, strictly ascending.</param>
    /// <returns>The canonical node's index, holding <c>wanted.Length</c> rows.</returns>
    public int DecodeChildSelected(
        in ArrayNode node, int childIndex, DType childDType, int childLength,
        ReadOnlySpan<int> wanted)
    {
        ArrayNode child = node.GetChild(childIndex);
        return DecodeNodeSelected(in child, childDType, childLength, wanted);
    }

    /// <summary>
    /// Decodes child <paramref name="childIndex"/> of <paramref name="node"/>. Charges
    /// <see cref="VortexLimits.MaxArrayDepth"/>, bounds-checks the index, resolves the encoding and
    /// dispatches. <b>Every decoder recurses through this</b>, never through
    /// <see cref="ArrayDecoder.Decode"/>.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    /// <param name="childDType">The child's DType, which only the parent can derive.</param>
    /// <param name="childLength">The child's row count, also derived by the parent.</param>
    /// <returns>The child's canonical node index.</returns>
    /// <exception cref="VortexFormatException">The index is out of range or the child is malformed.</exception>
    /// <exception cref="VortexUnsupportedException">This build does not decode the child's encoding.</exception>
    public int DecodeChild(in ArrayNode node, int childIndex, DType childDType, int childLength)
    {
        ArrayNode child = node.GetChild(childIndex);
        return DecodeNode(in child, childDType, childLength);
    }

    /// <summary>
    /// Asks child <paramref name="childIndex"/> of <paramref name="node"/> to answer <paramref name="predicate"/> over its
    /// rows without decoding them, as a parent whose rows are its child's under a label or a transform moves a predicate
    /// into the child's domain: false when the child's encoding declines.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    /// <param name="childDType">The child's DType.</param>
    /// <param name="childLength">The child's row count.</param>
    /// <param name="predicate">The predicate, in the child's domain.</param>
    /// <param name="bits">Receives the child's answer.</param>
    internal bool TryEvaluateChild(
        in ArrayNode node, int childIndex, DType childDType, int childLength, Compute.EncodedPredicate predicate,
        ref Compute.PredicateBits bits)
    {
        ArrayNode child = node.GetChild(childIndex);
        ArrayDecoder decoder = ArrayDecoderTable.Require(_scan, child.Encoding, child.EncodingSpecIndex);
        return decoder.EvaluatesWithoutFullDecode
            && decoder.TryEvaluate(this, in child, childDType, childLength, predicate, ref bits);
    }

    /// <summary>
    /// Asks child <paramref name="childIndex"/> of <paramref name="node"/> to answer <paramref name="question"/>, already
    /// moved into the child's integer patterns: false when the child's encoding declines.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    /// <param name="childDType">The child's integer DType.</param>
    /// <param name="childLength">The child's row count.</param>
    /// <param name="question">The question on the child's patterns.</param>
    /// <param name="bits">Receives the child's answer.</param>
    internal bool TryEvaluateIntegersChild(
        in ArrayNode node, int childIndex, DType childDType, int childLength, in Compute.IntegerQuestion question,
        ref Compute.PredicateBits bits)
    {
        ArrayNode child = node.GetChild(childIndex);
        ArrayDecoder decoder = ArrayDecoderTable.Require(_scan, child.Encoding, child.EncodingSpecIndex);
        return decoder.TryEvaluateIntegers(this, in child, childDType, childLength, in question, ref bits);
    }

    /// <summary>Whether <paramref name="node"/>'s encoding decodes a range of its rows, children included.</summary>
    /// <param name="node">The node.</param>
    internal bool DecodesRange(in ArrayNode node) =>
        ArrayDecoderTable.Require(_scan, node.Encoding, node.EncodingSpecIndex).DecodesRange(this, in node);

    /// <summary>Whether <paramref name="node"/>'s decode materializes nothing proportional to its rows, children included.</summary>
    /// <param name="node">The node.</param>
    /// <param name="dtype">The DType it decodes to.</param>
    internal bool MaterializesNothing(in ArrayNode node, DType dtype) =>
        ArrayDecoderTable.Require(_scan, node.Encoding, node.EncodingSpecIndex).MaterializesNothing(this, in node, dtype);

    /// <summary>Whether child <paramref name="childIndex"/> of <paramref name="node"/> materializes nothing proportional to its rows.</summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    /// <param name="childDType">The child's DType.</param>
    public bool ChildMaterializesNothing(in ArrayNode node, int childIndex, DType childDType)
    {
        ArrayNode child = node.GetChild(childIndex);
        return MaterializesNothing(in child, childDType);
    }

    /// <summary>Whether a validity child at <paramref name="validityChildIndex"/>, when there is one, materializes nothing.</summary>
    /// <param name="node">The array node.</param>
    /// <param name="validityChildIndex">Where the validity child sits, when present.</param>
    public bool ValidityMaterializesNothing(in ArrayNode node, int validityChildIndex) =>
        node.ChildCount <= validityChildIndex ||
        ChildMaterializesNothing(in node, validityChildIndex, Types.Bool(Nullability.NonNullable));

    /// <summary>
    /// Whether child <paramref name="childIndex"/> of <paramref name="node"/> reaches a selection of
    /// its rows without decoding the rest, at about the cost of the rows it names.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    /// <param name="childDType">The child's DType.</param>
    internal bool ChildSelectsByRow(in ArrayNode node, int childIndex, DType childDType)
    {
        ArrayNode child = node.GetChild(childIndex);
        ArrayDecoder decoder = ArrayDecoderTable.Require(_scan, child.Encoding, child.EncodingSpecIndex);
        return decoder.SelectsByRow && decoder.SelectsWithoutFullDecodeOf(this, in child, childDType);
    }

    /// <summary>Whether <paramref name="node"/> reaches a selection of its rows without decoding the rest.</summary>
    /// <param name="node">The node.</param>
    /// <param name="dtype">The DType it decodes to.</param>
    internal bool SelectsWithoutFullDecode(in ArrayNode node, DType dtype) =>
        ArrayDecoderTable.Require(_scan, node.Encoding, node.EncodingSpecIndex).SelectsWithoutFullDecodeOf(this, in node, dtype);

    /// <summary>
    /// Whether child <paramref name="childIndex"/> of <paramref name="node"/> reaches a selection of
    /// its rows without decoding the rest.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    /// <param name="childDType">The child's DType.</param>
    /// <remarks>
    /// What a parent that pushes a selection into its children asks of each. A child that does not
    /// would be decoded whole again by every batch of a take, where the reader's retained chunk
    /// decodes it once; and one that decodes to views is no exception, since its decode can still
    /// walk every row it holds, a string column checking each value is UTF-8.
    /// </remarks>
    internal bool ChildSelectsWithoutFullDecode(in ArrayNode node, int childIndex, DType childDType)
    {
        ArrayNode child = node.GetChild(childIndex);
        return SelectsWithoutFullDecode(in child, childDType);
    }

    /// <summary>Whether child <paramref name="childIndex"/> of <paramref name="node"/> decodes a range of its rows.</summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    public bool ChildDecodesRange(in ArrayNode node, int childIndex)
    {
        ArrayNode child = node.GetChild(childIndex);
        return DecodesRange(in child);
    }

    /// <summary>Whether every child of <paramref name="node"/> decodes a range of its rows, a validity child included.</summary>
    /// <param name="node">The parent node.</param>
    public bool ChildrenDecodeRange(in ArrayNode node)
    {
        for (int i = 0; i < node.ChildCount; i++)
        {
            if (!ChildDecodesRange(in node, i))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Decodes rows <c>[start, start + count)</c> of child <paramref name="childIndex"/>, which
    /// <see cref="ChildDecodesRange"/> must have answered for.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    /// <param name="childDType">The child's DType.</param>
    /// <param name="childLength">The child's whole row count.</param>
    /// <param name="start">The first row of the range.</param>
    /// <param name="count">How many rows.</param>
    /// <returns>The child's index in the batch's arena, holding <paramref name="count"/> rows.</returns>
    public int DecodeChildRange(
        in ArrayNode node, int childIndex, DType childDType, int childLength, int start, int count)
    {
        ArrayNode child = node.GetChild(childIndex);
        return DecodeNodeRange(in child, childDType, childLength, start, count);
    }

    /// <summary>
    /// Child <paramref name="childIndex"/>'s rows as <paramref name="rows"/> asks for them: what a parent that decodes its
    /// whole, a range and a selection through one core asks of each child.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    /// <param name="childDType">The child's DType.</param>
    /// <param name="childLength">The child's whole row count.</param>
    /// <param name="start">The first row of the range, when <paramref name="rows"/> asks for one.</param>
    /// <param name="count">How many rows the range holds, when <paramref name="rows"/> asks for one.</param>
    /// <param name="wanted">The rows a selection names, when <paramref name="rows"/> asks for them.</param>
    /// <param name="rows">Which rows.</param>
    /// <returns>The child's index in the batch's arena.</returns>
    internal int DecodeChildRows(
        in ArrayNode node, int childIndex, DType childDType, int childLength, int start, int count,
        ReadOnlySpan<int> wanted, ChildRows rows) => rows switch
    {
        ChildRows.Whole => DecodeChild(in node, childIndex, childDType, childLength),
        ChildRows.Range => DecodeChildRange(in node, childIndex, childDType, childLength, start, count),
        ChildRows.Selected => DecodeChildSelected(in node, childIndex, childDType, childLength, wanted),
        _ => throw new UnreachableException($"Rows {(byte)rows} is not defined."),
    };

    /// <summary>
    /// Decodes rows <c>[start, start + count)</c> of child <paramref name="childIndex"/> with
    /// <paramref name="reference"/> added to every value, wrapping, when its decoder adds it in the
    /// pass that unpacks them -- <c>fastlanes.bitpacked</c>, a frame of reference's usual child --
    /// and returns -1 when it does not, for the caller to add it itself.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    /// <param name="childDType">The child's DType, an integer primitive.</param>
    /// <param name="childLength">The child's whole row count.</param>
    /// <param name="start">The first row; with <paramref name="count"/>, the child's every row or a range it decodes.</param>
    /// <param name="count">How many rows.</param>
    /// <param name="reference">The bits to add, the element width's low ones.</param>
    /// <returns>The child's index in the batch's arena, holding <paramref name="count"/> rows; or -1.</returns>
    internal int DecodeChildAdding(
        in ArrayNode node, int childIndex, DType childDType, int childLength, int start, int count, ulong reference)
    {
        ArrayNode child = node.GetChild(childIndex);
        if (ArrayDecoderTable.Require(_scan, child.Encoding, child.EncodingSpecIndex) is not Decoders.Compressed.BitPackedDecoder)
        {
            return -1;
        }

        _here = _next;
        _next = Grants.None;
        VortexLimits.CheckDepth(++_depth, VortexLimits.MaxArrayDepth, "Array");
        if (childLength < 0 || start < 0 || count <= 0 || (long)start + count > childLength)
        {
            ArraysThrow.Format(
                $"A range of [{start}, {(long)start + count}) escapes an array node of {childLength} rows.");
        }

        int result = Decoders.Compressed.BitPackedDecoder.DecodeAdding(this, in child, childDType, childLength, start, count, reference);
        _depth--;
        return result;
    }

    /// <summary>Decodes rows <c>[start, start + count)</c> of a root, as <see cref="DecodeRoot(in ArrayNode, DType, int, bool)"/> decodes it whole.</summary>
    internal int DecodeRootRange(
        in ArrayNode node, DType dtype, int length, int start, int count, bool keepEncoding)
    {
        _depth = 0;
        _next = keepEncoding ? Grants.Encoding : Grants.None;
        return DecodeNodeRange(in node, dtype, length, start, count);
    }

    /// <summary>
    /// Decodes child <paramref name="childIndex"/> of <paramref name="node"/> once for the scan
    /// rather than once per batch, and hands the caller a window onto it.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    /// <param name="childDType">The child's DType.</param>
    /// <param name="childLength">The child's row count.</param>
    /// <returns>The child's index in the batch's arena, holding every row.</returns>
    /// <remarks>
    /// <para>
    /// For a child <b>every row of the parent shares</b>: a dictionary's values, where a batch that
    /// wants one row still needs the entry that row points at, so the selection never narrows it and
    /// each batch decodes the whole of it again. On a chunk larger than the batch that is the same
    /// waste the flat reader's retention exists for, and the same holds for every window of a chunk
    /// the reader decodes in windows.
    /// </para>
    /// <para>
    /// Retained only inside a reader-opened scope, which is what says the node outlives the batch.
    /// Outside one, this is <see cref="DecodeChild"/> and nothing more. Inside a retained decode the
    /// child is retained one level down and lent to the entry being decoded, which then keeps it
    /// from eviction; inside a child's own decode it is decoded in place. The window costs a handful
    /// of records: a slice's buffers are views onto the retained arena, whose entry cannot be
    /// evicted while the batch or the entry that reads it is alive.
    /// </para>
    /// <para>
    /// Internal where <see cref="DecodeChild"/> is public, because what it promises is a property
    /// of this scan's retention and not of the decoding contract: a decoder outside this assembly
    /// would be given a lifetime rule to honour in exchange for a gain only some encodings can
    /// take.
    /// </para>
    /// </remarks>
    internal int DecodeChildShared(in ArrayNode node, int childIndex, DType childDType, int childLength)
    {
        ArrayNode child = node.GetChild(childIndex);
        if (_scan.NodeCheckScope is not uint segment ||
            ScanContext.ChildKey(segment, child.Index) is not long key)
        {
            return DecodeSharedChild(in child, childDType, childLength);
        }

        if (_scan.IsRetaining)
        {
            // Inside a retained decode, a window's, the child is retained one level down and lent
            // to the entry being decoded, so every window of the chunk reads the one decode of it;
            // below that level it is decoded in place.
            if (!_scan.CanRetainChild)
            {
                return DecodeSharedChild(in child, childDType, childLength);
            }

            if (!_scan.TryGetRetainedChild(key, out CanonicalArena lent, out int lentNode))
            {
                // Reserved before a byte of it is decoded, at what its header says: a scan that reserves nothing asks nothing.
                _scan.RaiseFor(StatedBytes(in child, childDType, childLength));
                lent = _scan.BeginRetainedChildDecode();
                lentNode = -1;
                try
                {
                    lentNode = DecodeSharedChild(in child, childDType, childLength);
                }
                finally
                {
                    _scan.EndRetainedChildDecode(lentNode);
                }
            }

            return Layouts.CanonicalSlice.LendAcross(lent, Canonical, lentNode, 0, childLength);
        }

        if (!_scan.TryGetRetained(key, out CanonicalArena held, out int retained))
        {
            _scan.RaiseFor(StatedBytes(in child, childDType, childLength));
            held = _scan.BeginRetainedDecode();
            retained = -1;
            try
            {
                retained = DecodeSharedChild(in child, childDType, childLength);
            }
            finally
            {
                _scan.EndRetainedDecode(retained);
            }
        }

        return Layouts.CanonicalSlice.LendAcross(held, Canonical, retained, 0, childLength);
    }

    /// <summary>
    /// What a decode of every row of <paramref name="child"/> holds, as far as its header says it before a byte is
    /// decoded: its values at their width, a text's view, 16 bytes, and its bytes when a zstd node says what its frames
    /// hold decompressed, each buffer at the block the pool gives it. What a scan that reserves its memory reserves
    /// before it decodes a child whole (<see cref="ScanContext.RaiseFor"/>); 0 for a shape no header says, whose decode
    /// takes what the budget holds and, refused a block, is run again once that is reserved.
    /// </summary>
    internal static long StatedBytes(in ArrayNode child, DType dtype, int length)
    {
        if (length <= 0)
        {
            return 0;
        }

        switch (dtype.Kind)
        {
            case DTypeKind.Bool:
                return InBlocks((length + 7L) >> 3);
            case DTypeKind.Primitive:
                return InBlocks((long)length * dtype.PType.ByteWidth());
            case DTypeKind.Utf8 or DTypeKind.Binary:
                long texts = child.Encoding == ArrayEncodingId.Zstd ? Decoders.Compressed.ZstdDecoder.StatedBytes(in child) : 0;
                return InBlocks(16L * length) + InBlocks(texts);
            default:
                return 0;
        }
    }

    /// <summary><paramref name="bytes"/> at the block the pool rents for them: its size class, a power of two.</summary>
    private static long InBlocks(long bytes) =>
        bytes <= 0 ? 0 : bytes > int.MaxValue ? bytes : MemoryAccount.Pool.CapacityFor((int)bytes);

    /// <summary>
    /// Decodes a child every range of its parent reads whole, a patch set or run ends: once for all
    /// the ranges, through <see cref="DecodeChildShared"/>, when its decode materializes anything,
    /// and in place when it is a view, which retaining would only cost an entry.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    /// <param name="childDType">The child's DType.</param>
    /// <param name="childLength">The child's row count.</param>
    /// <returns>The child's index in the batch's arena, holding every row.</returns>
    internal int DecodeWholeChild(in ArrayNode node, int childIndex, DType childDType, int childLength) =>
        ChildMaterializesNothing(in node, childIndex, childDType)
            ? DecodeChild(in node, childIndex, childDType, childLength)
            : DecodeChildShared(in node, childIndex, childDType, childLength);

    /// <summary>
    /// Whether a child decoded whole now (<see cref="DecodeWholeChild"/>) serves every batch of the chunk rather than this
    /// one alone: inside a reader's scope over the node, which says the node outlives the batch.
    /// </summary>
    internal bool SharesWholeChildren => _scan.NodeCheckScope is not null;

    /// <summary>
    /// Whether a range or a take of a node is better off decoding, of a child every range of the node reads whole, the part
    /// it reads: when the scan reads a few rows of the chunk, and outside a reader's scope over the node, where a child
    /// decoded whole serves this batch alone, a chunk read by its granules among them.
    /// </summary>
    internal bool ReadsPartsOfChildren => _scan.Share != ChunkShare.Whole || ReadsNodeOnce;

    /// <summary>
    /// Whether what a decode of a node reads again for each batch, the frame its rows lie in, is read for this batch alone,
    /// or for few enough that keeping it whole costs more.
    /// </summary>
    internal bool ReadsNodeOnce => _scan.FewRowsOfChunks || _scan.NodeCheckScope is null || _scan.Share == ChunkShare.Once;

    /// <summary>
    /// Whether this scan holds child <paramref name="childIndex"/> of <paramref name="node"/> decoded whole already
    /// (<see cref="DecodeWholeChild"/>), which a range of the node then slices rather than decode its part again.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="childIndex">0-based child position.</param>
    internal bool ChildRetained(in ArrayNode node, int childIndex) =>
        _scan.NodeCheckScope is uint segment
        && ScanContext.ChildKey(segment, node.GetChild(childIndex).Index) is long key
        && _scan.TryPeekRetained(key, out _, out _);

    /// <summary>
    /// Shared children materialized, across every scan in the process: once per chunk when they are
    /// shared as they should be, once per window or per batch when they are not.
    /// </summary>
    /// <remarks>
    /// Internal and diagnostic: without it, a child decoded once per window rather than once per
    /// chunk is invisible to the tests. Counted only while a test listens (<see cref="CountSharedChildren"/>):
    /// written by every lane at each shared child, its line of cache was shared by all of them for an
    /// observation no one made.
    /// </remarks>
    internal static long SharedChildrenDecoded;

    // The tests that listen to SharedChildrenDecoded now: a plain read where a shared child is decoded, which no lane writes.
    private static int s_sharedChildrenListeners;

    /// <summary>Counts <see cref="SharedChildrenDecoded"/> until the scope ends, for a test.</summary>
    internal static CanonicalArena.Listening CountSharedChildren()
    {
        System.Threading.Interlocked.Increment(ref s_sharedChildrenListeners);
        return new CanonicalArena.Listening(static () => System.Threading.Interlocked.Decrement(ref s_sharedChildrenListeners));
    }

    private int DecodeSharedChild(in ArrayNode child, DType childDType, int childLength)
    {
        if (s_sharedChildrenListeners > 0)
        {
            Atomic.Increment(ref SharedChildrenDecoded);
        }

        return DecodeNode(in child, childDType, childLength);
    }

    /// <summary>
    /// Opens a scope in which one node's validation walk may be remembered across the batches that
    /// visit it.
    /// </summary>
    /// <param name="segmentId">The segment the blob being decoded came from.</param>
    /// <returns>What was in force, to be restored by <see cref="EndNodeCheckScope"/>.</returns>
    /// <remarks>
    /// Opened by the reader and never by a decoder, because only the reader knows the two facts
    /// that make remembering sound: which segment the blob came from - a decoder sees nodes, not
    /// segments - and whether the node is bigger than the batch, below which it is visited once and
    /// there is nothing to remember.
    /// </remarks>
    internal uint? BeginNodeCheckScope(uint segmentId) => _scan.BeginNodeCheckScope(segmentId);

    /// <summary>Restores what <see cref="BeginNodeCheckScope"/> displaced.</summary>
    /// <param name="previous">Its return value.</param>
    internal void EndNodeCheckScope(uint? previous) => _scan.EndNodeCheckScope(previous);

    /// <summary>
    /// Whether an O(n) validation of <paramref name="node"/> has already run and passed in this
    /// scan, so this decode may skip it.
    /// </summary>
    /// <param name="node">The node about to be walked.</param>
    /// <returns><see langword="false"/> whenever there is any doubt, so the walk runs.</returns>
    /// <remarks>
    /// <para>
    /// A check that is a property of the node may be asked once. That the run ends of a run-end
    /// array ascend, or that patch indices ascend, are facts about bytes that do not change between
    /// batches, and re-establishing them can dominate a selective take of a node that many batches
    /// visit.
    /// </para>
    /// <para>
    /// It is not a way to skip validation. Outside a reader-opened scope this returns false, so a
    /// full scan, a filter and every first visit walk in full; only a node already walked and
    /// passed in this same scan is spared, and only from the second visit onward. A malformed file
    /// still throws on its first batch, which is the batch that would have thrown anyway.
    /// </para>
    /// <para>
    /// The bytes of a mapped file are the file's, and a process that rewrites it under the scan
    /// changes them after the walk. So a kernel that skips a remembered walk still writes through
    /// bounds-checked spans, as <c>Patches.Scatter</c> does: the rewrite then costs an exception,
    /// never memory. One that wrote through an unchecked offset on the strength of this answer
    /// would be unsound.
    /// </para>
    /// </remarks>
    public bool IsNodeChecked(in ArrayNode node) =>
        _scan.NodeCheckScope is uint segment &&
        ScanContext.NodeCheckKey(segment, node.Index) is long key &&
        _scan.IsNodeChecked(key);

    /// <summary>Records that <paramref name="node"/>'s validation walk ran and passed.</summary>
    /// <param name="node">The node just walked.</param>
    public void MarkNodeChecked(in ArrayNode node)
    {
        if (_scan.NodeCheckScope is uint segment &&
            ScanContext.NodeCheckKey(segment, node.Index) is long key)
        {
            _scan.MarkNodeChecked(key);
        }
    }

    /// <summary>
    /// The table this scan's decoder built from <paramref name="node"/> and kept (<see cref="KeepTable"/>) under
    /// <paramref name="tag"/>, for a range of the node after its first: a decode of a node bigger than its batch.
    /// </summary>
    /// <param name="node">The node about to be read.</param>
    /// <param name="tag">What the table was built against, which must match.</param>
    /// <param name="table">The table.</param>
    /// <param name="facts">What the decoder kept with it.</param>
    /// <returns><see langword="false"/> outside a reader-opened scope, or when none is kept: the decoder builds it.</returns>
    /// <remarks>
    /// A table is held to what <see cref="IsNodeChecked"/> holds a verdict to: a fact of the node's bytes, named within
    /// one scan, whose kernels still bound what they read by the table.
    /// </remarks>
    internal bool TryKeptTable(scoped in ArrayNode node, long tag, out ReadOnlySpan<long> table, out long facts)
    {
        if (_scan.NodeCheckScope is uint segment
            && ScanContext.NodeCheckKey(segment, node.Index) is long key
            && _scan.TryNodeTable(key, tag, out Block<long> kept, out facts))
        {
            table = kept;
            return true;
        }

        table = default;
        facts = 0;
        return false;
    }

    /// <summary>
    /// Keeps <paramref name="table"/>, built from <paramref name="node"/> in a block of the pool, for this scan's next
    /// ranges of the node.
    /// </summary>
    /// <param name="node">The node it was built from.</param>
    /// <param name="tag">What it was built against.</param>
    /// <param name="facts">What the decoder keeps with it.</param>
    /// <param name="table">The table, which the context owns when this returns true.</param>
    /// <returns>Whether it is kept; when not, outside a reader-opened scope, the caller still owns it.</returns>
    internal bool KeepTable(in ArrayNode node, long tag, long facts, Block<long> table)
    {
        if (_scan.NodeCheckScope is uint segment && ScanContext.NodeCheckKey(segment, node.Index) is long key)
        {
            _scan.KeepNodeTable(key, tag, facts, table);
            return true;
        }

        return false;
    }

    /// <summary>
    /// The rows set in <paramref name="bits"/> before row <paramref name="start"/>: for a node read
    /// a range at a time, where a range's first value sits among the valid ones alone.
    /// </summary>
    /// <param name="node">The node whose validity <paramref name="bits"/> is, whole.</param>
    /// <param name="bits">The validity bitmap.</param>
    /// <param name="bitOffset">Its first row's bit.</param>
    /// <param name="start">The range's first row.</param>
    /// <remarks>
    /// Inside a reader-opened scope, the count starts from the one this context made for the
    /// range before of the same node, which a context reads in ascending order: a chunk's ranges
    /// then count its bitmap once between them, not once each from its first row.
    /// </remarks>
    internal int ValidBefore(in ArrayNode node, ReadOnlySpan<byte> bits, int bitOffset, int start)
    {
        if (_scan.NodeCheckScope is not uint segment ||
            ScanContext.NodeCheckKey(segment, node.Index) is not long key)
        {
            return Decoders.Canonical.BitmapKernels.CountSet(bits, bitOffset, start);
        }

        int count = _scan.TryValidBefore(key, out int from, out int counted) && from <= start
            ? counted + Decoders.Canonical.BitmapKernels.CountSet(bits, bitOffset + from, start - from)
            : Decoders.Canonical.BitmapKernels.CountSet(bits, bitOffset, start);
        _scan.RememberValidBefore(key, start, count);
        return count;
    }

    /// <summary>
    /// The shared validity rule: resolve a node's optional validity child into a
    /// <see cref="Validity"/>, collapsing a constant bitmap.
    /// </summary>
    /// <param name="node">The parent node.</param>
    /// <param name="firstValidityChildIndex">
    /// The serialized index the validity child would occupy: the number of non-validity children
    /// that precede it.
    /// </param>
    /// <param name="nullability">The inherited DType's nullability, which disambiguates an absent child.</param>
    /// <param name="length">The parent's row count; the validity child must match it.</param>
    /// <returns>
    /// <see cref="Validity.NonNullable"/> or <see cref="Validity.AllValid"/> when the child is
    /// absent; <see cref="Validity.AllInvalid"/> or <see cref="Validity.AllValid"/> when the
    /// decoded bitmap turns out to be constant; otherwise <see cref="Validity.Bitmap"/>.
    /// </returns>
    /// <remarks>
    /// The validity array may itself be encoded - constant, dict, runend, bitpacked over bool - so
    /// this goes through the normal decode dispatch and never a bitmap fast path. The collapse is
    /// required, not an optimization: <c>AllInvalid</c> reaches the wire as a
    /// <c>vortex.constant(false)</c> child, and an all-null column must report
    /// <see cref="ValidityKind.AllInvalid"/> so that a caller can skip the per-row check instead of
    /// asking every row.
    /// </remarks>
    /// <exception cref="VortexFormatException">
    /// The child count is neither <paramref name="firstValidityChildIndex"/> nor one more, or the
    /// decoded child is not a Bool of exactly <paramref name="length"/> rows.
    /// </exception>
    public Validity DecodeValidity(
        in ArrayNode node,
        int firstValidityChildIndex,
        Nullability nullability,
        int length)
    {
        int childCount = node.ChildCount;

        if (childCount == firstValidityChildIndex)
        {
            return Validity.FromNullability(nullability);
        }

        if (childCount != firstValidityChildIndex + 1)
        {
            ArraysThrow.Format(
                $"An array with validity has {firstValidityChildIndex} or " +
                $"{firstValidityChildIndex + 1} children; this one has {childCount}.");
        }

        return DecodeValidityChild(in node, firstValidityChildIndex, length);
    }

    /// <summary>
    /// The validity the child at <paramref name="childIndex"/> holds, for an array that places its
    /// validity child elsewhere than after its other children and has already counted them.
    /// </summary>
    /// <param name="node">The array node.</param>
    /// <param name="childIndex">Where the validity child sits.</param>
    /// <param name="length">The node's row count.</param>
    /// <returns>The validity, collapsed as <see cref="DecodeValidity"/> collapses it.</returns>
    /// <exception cref="VortexFormatException">The child is not a Bool of exactly <paramref name="length"/> rows.</exception>
    public Validity DecodeValidityChild(in ArrayNode node, int childIndex, int length)
    {
        // A validity child is always a non-nullable Bool of exactly the parent's length.
        DType boolType = Types.Bool(Nullability.NonNullable);
        int decoded = DecodeChild(in node, childIndex, boolType, length);

        CanonicalNode bits = Canonical.GetNode(decoded);
        if (bits.Kind != CanonicalKind.Bool)
        {
            ArraysThrow.Format($"A validity child decoded to {bits.Kind}, not Bool.");
        }

        if (bits.Length != length)
        {
            ArraysThrow.Format(
                $"A validity child of {bits.Length} rows cannot describe an array of {length}.");
        }

        if (length == 0)
        {
            return Validity.AllValid;
        }

        return ClassifyValidityBits(bits.Bits.Span, bits.BitOffset, length) switch
        {
            ValidityBitmapShape.AllClear => Validity.AllInvalid,
            ValidityBitmapShape.AllSet => Validity.AllValid,
            _ => Validity.Bitmap(decoded),
        };
    }

    /// <summary>
    /// The validity of the rows at <paramref name="wanted"/> of <paramref name="node"/>, read as
    /// <see cref="DecodeValidity"/> reads the whole and then gathered: the validity child's wanted
    /// rows selected, and only those classified.
    /// </summary>
    /// <param name="node">The array node.</param>
    /// <param name="firstValidityChildIndex">Where the validity child sits, when present.</param>
    /// <param name="nullability">The node's declared nullability.</param>
    /// <param name="length">The node's whole row count.</param>
    /// <param name="wanted">Row indices, strictly ascending, all in <c>[0, length)</c>.</param>
    /// <remarks>
    /// The whole bitmap, classified, then filtered and classified again, is what a selection
    /// decoding its node whole would produce; classifying the selected bits alone gives the same
    /// collapse, at the cost of the rows wanted rather than of every row the node holds.
    /// </remarks>
    public Validity DecodeValiditySelected(
        in ArrayNode node, int firstValidityChildIndex, Nullability nullability, int length, ReadOnlySpan<int> wanted)
    {
        int childCount = node.ChildCount;
        if (childCount == firstValidityChildIndex)
        {
            return Validity.FromNullability(nullability);
        }

        if (childCount != firstValidityChildIndex + 1)
        {
            ArraysThrow.Format(
                $"An array with validity has {firstValidityChildIndex} or " +
                $"{firstValidityChildIndex + 1} children; this one has {childCount}.");
        }

        return DecodeValidityChildSelected(in node, firstValidityChildIndex, length, wanted);
    }

    /// <summary>
    /// The validity of the rows at <paramref name="wanted"/> the child at <paramref name="childIndex"/>
    /// holds, read as <see cref="DecodeValidityChild"/> reads the whole.
    /// </summary>
    /// <param name="node">The array node.</param>
    /// <param name="childIndex">Where the validity child sits.</param>
    /// <param name="length">The node's whole row count.</param>
    /// <param name="wanted">Row indices, strictly ascending, all in <c>[0, length)</c>.</param>
    /// <returns>The selected rows' validity, collapsed.</returns>
    /// <exception cref="VortexFormatException">The child is not a Bool, or selects another row count.</exception>
    public Validity DecodeValidityChildSelected(in ArrayNode node, int childIndex, int length, ReadOnlySpan<int> wanted)
    {
        DType boolType = Types.Bool(Nullability.NonNullable);
        int decoded = DecodeChildSelected(in node, childIndex, boolType, length, wanted);

        CanonicalNode bits = Canonical.GetNode(decoded);
        if (bits.Kind != CanonicalKind.Bool)
        {
            ArraysThrow.Format($"A validity child decoded to {bits.Kind}, not Bool.");
        }

        if (bits.Length != wanted.Length)
        {
            ArraysThrow.Format(
                $"A validity child selected {bits.Length} rows where {wanted.Length} were wanted.");
        }

        if (wanted.IsEmpty)
        {
            return Validity.AllValid;
        }

        return ClassifyValidityBits(bits.Bits.Span, bits.BitOffset, wanted.Length) switch
        {
            ValidityBitmapShape.AllClear => Validity.AllInvalid,
            ValidityBitmapShape.AllSet => Validity.AllValid,
            _ => Validity.Bitmap(decoded),
        };
    }

    /// <summary>
    /// Whether the validity child at <paramref name="firstValidityChildIndex"/>, when there is one,
    /// decodes a range of its rows.
    /// </summary>
    /// <param name="node">The array node.</param>
    /// <param name="firstValidityChildIndex">Where the validity child sits, when present.</param>
    public bool ValidityDecodesRange(in ArrayNode node, int firstValidityChildIndex) =>
        node.ChildCount <= firstValidityChildIndex || ChildDecodesRange(in node, firstValidityChildIndex);

    /// <summary>
    /// The validity of rows <c>[start, start + count)</c> of <paramref name="node"/>, read as
    /// <see cref="DecodeValidity"/> reads the whole.
    /// </summary>
    /// <param name="node">The array node.</param>
    /// <param name="firstValidityChildIndex">Where the validity child sits, when present.</param>
    /// <param name="nullability">The node's declared nullability.</param>
    /// <param name="length">The node's whole row count.</param>
    /// <param name="start">The first row of the range.</param>
    /// <param name="count">How many rows.</param>
    public Validity DecodeValidityRange(
        in ArrayNode node, int firstValidityChildIndex, Nullability nullability, int length, int start, int count)
    {
        int childCount = node.ChildCount;
        if (childCount == firstValidityChildIndex)
        {
            return Validity.FromNullability(nullability);
        }

        if (childCount != firstValidityChildIndex + 1)
        {
            ArraysThrow.Format(
                $"An array with validity has {firstValidityChildIndex} or " +
                $"{firstValidityChildIndex + 1} children; this one has {childCount}.");
        }

        return DecodeValidityChildRange(in node, firstValidityChildIndex, length, start, count);
    }

    /// <summary>
    /// The validity the child at <paramref name="childIndex"/> gives the rows <paramref name="rows"/> asks for, read as
    /// <see cref="DecodeValidityChild"/> reads the whole: a parent whose validity child comes before its others reads it so.
    /// </summary>
    /// <param name="node">The array node.</param>
    /// <param name="childIndex">Where the validity child sits.</param>
    /// <param name="length">The node's whole row count.</param>
    /// <param name="start">The first row of the range, when <paramref name="rows"/> asks for one.</param>
    /// <param name="count">How many rows the range holds, when <paramref name="rows"/> asks for one.</param>
    /// <param name="wanted">The rows a selection names, when <paramref name="rows"/> asks for them.</param>
    /// <param name="rows">Which rows.</param>
    /// <returns>Those rows' validity, collapsed.</returns>
    internal Validity DecodeValidityChildRows(
        in ArrayNode node, int childIndex, int length, int start, int count, ReadOnlySpan<int> wanted, ChildRows rows) => rows switch
    {
        ChildRows.Whole => DecodeValidityChild(in node, childIndex, length),
        ChildRows.Range => DecodeValidityChildRange(in node, childIndex, length, start, count),
        ChildRows.Selected => DecodeValidityChildSelected(in node, childIndex, length, wanted),
        _ => throw new UnreachableException($"Rows {(byte)rows} is not defined."),
    };

    private Validity DecodeValidityChildRange(in ArrayNode node, int childIndex, int length, int start, int count)
    {
        DType boolType = Types.Bool(Nullability.NonNullable);
        int decoded = DecodeChildRange(in node, childIndex, boolType, length, start, count);
        CanonicalNode bits = Canonical.GetNode(decoded);
        if (bits.Kind != CanonicalKind.Bool)
        {
            ArraysThrow.Format($"A validity child decoded to {bits.Kind}, not Bool.");
        }

        if (bits.Length != count)
        {
            ArraysThrow.Format(
                $"A validity child of {bits.Length} rows cannot describe a range of {count}.");
        }

        return ClassifyValidityBits(bits.Bits.Span, bits.BitOffset, count) switch
        {
            ValidityBitmapShape.AllClear => Validity.AllInvalid,
            ValidityBitmapShape.AllSet => Validity.AllValid,
            _ => Validity.Bitmap(decoded),
        };
    }

    /// <summary>
    /// Allocates a canonical node of <paramref name="kind"/> with only the four common fields set.
    /// Prefer the typed <c>CanonicalArena.AddXxx</c> builders, which validate their buffers.
    /// </summary>
    /// <param name="kind">The canonical form.</param>
    /// <param name="dtype">The DType the node produces.</param>
    /// <param name="length">Row count.</param>
    /// <param name="validity">Per-row validity.</param>
    /// <returns>The new node's index.</returns>
    public int NewCanonical(CanonicalKind kind, DType dtype, int length, Validity validity) =>
        Canonical.AddBare(kind, dtype, length, validity);

    // ---------------------------------------------------------------- shared validation helpers

    /// <summary>Requires an exact child count.</summary>
    /// <param name="actual">The node's child count.</param>
    /// <param name="expected">What the encoding's contract requires.</param>
    /// <param name="encodingId">The encoding id, for the message.</param>
    /// <exception cref="VortexFormatException">The counts differ.</exception>
    public static void RequireChildCount(int actual, int expected, string encodingId)
    {
        if (actual != expected)
        {
            ThrowChildCount(actual, expected, expected, encodingId);
        }
    }

    /// <summary>Requires a child count in an inclusive range.</summary>
    /// <param name="actual">The node's child count.</param>
    /// <param name="min">Smallest legal count.</param>
    /// <param name="max">Largest legal count.</param>
    /// <param name="encodingId">The encoding id, for the message.</param>
    /// <exception cref="VortexFormatException">The count is outside the range.</exception>
    public static void RequireChildCount(int actual, int min, int max, string encodingId)
    {
        if (actual < min || actual > max)
        {
            ThrowChildCount(actual, min, max, encodingId);
        }
    }

    /// <summary>Requires an exact buffer count.</summary>
    /// <param name="actual">The node's buffer count.</param>
    /// <param name="expected">What the encoding's contract requires.</param>
    /// <param name="encodingId">The encoding id, for the message.</param>
    /// <exception cref="VortexFormatException">The counts differ.</exception>
    public static void RequireBufferCount(int actual, int expected, string encodingId)
    {
        if (actual != expected)
        {
            ThrowBufferCount(actual, expected, encodingId);
        }
    }

    /// <summary>
    /// Narrows a wire <c>u64</c> length to <see cref="int"/>. Every wire length goes through this:
    /// a <c>u64</c> row count is attacker-controlled and must never size an allocation unchecked.
    /// </summary>
    /// <param name="value">The wire value.</param>
    /// <param name="what">What the value counts, for the message.</param>
    /// <returns>The narrowed length.</returns>
    /// <exception cref="VortexFormatException">The value does not fit an <see cref="int"/>.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CheckedLength(ulong value, string what)
    {
        if (value > int.MaxValue)
        {
            ThrowLength(value, what);
        }

        return (int)value;
    }

    /// <summary>
    /// <see cref="CheckedLength(ulong, string)"/> for a value an encoding names: the message joins
    /// <paramref name="encodingId"/> and <paramref name="what"/> when it throws and never before, so
    /// a check that passes builds no string whatever the id.
    /// </summary>
    /// <param name="value">The wire value.</param>
    /// <param name="encodingId">The encoding the value belongs to.</param>
    /// <param name="what">What the value counts, after the id: <c>patch count</c>.</param>
    /// <returns>The narrowed length.</returns>
    /// <exception cref="VortexFormatException">The value does not fit an <see cref="int"/>.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CheckedLength(ulong value, string encodingId, string what)
    {
        if (value > int.MaxValue)
        {
            ThrowLength(value, encodingId, what);
        }

        return (int)value;
    }

    /// <summary>
    /// Multiplies two non-negative lengths. Every <c>len * width</c> goes through this: upstream
    /// leaves several of them unchecked and a wrap produces a short buffer that reads out of bounds.
    /// </summary>
    /// <param name="a">First factor.</param>
    /// <param name="b">Second factor.</param>
    /// <param name="what">What the product counts, for the message.</param>
    /// <returns>The product.</returns>
    /// <exception cref="VortexFormatException">Either factor is negative, or the product overflows.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CheckedMultiply(int a, int b, string what)
    {
        long product = (long)a * b;
        if (a < 0 || b < 0 || product > int.MaxValue)
        {
            ThrowMultiply(a, b, what);
        }

        return (int)product;
    }

    // ------------------------------------------------------------------------------ internals

    /// <summary>
    /// Counts <paramref name="byteLength"/> bytes a decode of this batch produces, or stands for,
    /// against <see cref="VortexReadOptions.MaxBatchDecompressedBytes"/>.
    /// </summary>
    /// <param name="byteLength">What one decode materializes, already within its own ceiling.</param>
    /// <exception cref="VortexFormatException">The batch would pass its ceiling.</exception>
    /// <remarks>Counted on the scan context, in 64-byte units rounded up, where it takes no room this context would add to every scan.</remarks>
    internal void ChargeBatch(int byteLength)
    {
        long units = _scan.BatchDecoded + ((byteLength + 63L) >> 6);
        if (units << 6 > Options.MaxBatchDecompressedBytes)
        {
            ThrowOverBatch(Options.MaxBatchDecompressedBytes);
        }

        _scan.BatchDecoded = (int)Math.Min(units, int.MaxValue);
    }

    internal void ResetBatch()
    {
        _depth = 0;
        _next = Grants.None;
        _here = Grants.None;
        _residualNext = false;
    }

    /// <summary>
    /// Lets the variant of the chunk a flat layout decodes next give its residual alone, when its shredding holds none
    /// of the keys the scan reads from residuals (<see cref="Indexes.VariantKeyReads.LeavesUnshredded"/>); false
    /// clears it, which the reader does after the decode.
    /// </summary>
    internal bool ResidualNext
    {
        set => _residualNext = value;
    }

    /// <summary>Takes <see cref="ResidualNext"/>, clearing it, so that no variant decoded below the one that takes it reads its residual alone.</summary>
    internal bool TakeResidual()
    {
        bool residual = _residualNext;
        _residualNext = false;
        return residual;
    }

    private int DecodeNode(in ArrayNode node, DType dtype, int length)
    {
        _here = _next;
        _next = Grants.None;

        // Semantic array depth. The FlatBuffers table budget charged at load counts tables, which
        // is a different quantity: only this one bounds how deep a decode recurses.
        VortexLimits.CheckDepth(++_depth, VortexLimits.MaxArrayDepth, "Array");

        if (length < 0)
        {
            ArraysThrow.Format($"An array node cannot produce {length} rows.");
        }

        if (dtype.IsDefault)
        {
            throw new ArgumentException("A node cannot be decoded without a DType.", nameof(dtype));
        }

        // One bounds-checked array index plus one virtual call, per node. Require rather than Get:
        // the id text is read out of the file's footer on demand and allocates, so only the
        // failing branch may ask for it.
        ArrayDecoder decoder = ArrayDecoderTable.Require(
            _scan, node.Encoding, node.EncodingSpecIndex);

        if (ReadsPresence && PresenceOf(decoder, in node, dtype, length, 0, length) is >= 0 and int presence)
        {
            _depth--;
            return presence;
        }

        int result = decoder.Decode(this, in node, dtype, length);
        _depth--;
        return result;
    }

    private int DecodeNodeSelected(
        in ArrayNode node, DType dtype, int length, ReadOnlySpan<int> wanted)
    {
        _here = _next;
        _next = Grants.None;
        VortexLimits.CheckDepth(++_depth, VortexLimits.MaxArrayDepth, "Array");

        if (length < 0)
        {
            ArraysThrow.Format($"An array node cannot produce {length} rows.");
        }

        if (dtype.IsDefault)
        {
            throw new ArgumentException("A node cannot be decoded without a DType.", nameof(dtype));
        }

        ArrayDecoder decoder = ArrayDecoderTable.Require(
            _scan, node.Encoding, node.EncodingSpecIndex);

        int result = decoder.DecodeSelected(this, in node, dtype, length, wanted);
        _depth--;
        return result;
    }

    private int DecodeNodeRange(in ArrayNode node, DType dtype, int length, int start, int count)
    {
        _here = _next;
        _next = Grants.None;
        VortexLimits.CheckDepth(++_depth, VortexLimits.MaxArrayDepth, "Array");

        if (length < 0)
        {
            ArraysThrow.Format($"An array node cannot produce {length} rows.");
        }

        if (start < 0 || count <= 0 || (long)start + count > length)
        {
            ArraysThrow.Format(
                $"A range of [{start}, {(long)start + count}) escapes an array node of {length} rows.");
        }

        if (dtype.IsDefault)
        {
            throw new ArgumentException("A node cannot be decoded without a DType.", nameof(dtype));
        }

        ArrayDecoder decoder = ArrayDecoderTable.Require(
            _scan, node.Encoding, node.EncodingSpecIndex);

        if (ReadsPresence && PresenceOf(decoder, in node, dtype, length, start, count) is >= 0 and int presence)
        {
            _depth--;
            return presence;
        }

        int result = decoder.DecodeRange(this, in node, dtype, length, start, count);
        _depth--;
        return result;
    }

    /// <summary>Whether a bit range is all zero, all one, or mixed. O(bits/8), no allocation.</summary>
    internal static ValidityBitmapShape ClassifyValidityBits(ReadOnlySpan<byte> bits, int bitOffset, int length)
    {
        long endExclusive = (long)bitOffset + length;
        int lastByte = (int)((endExclusive - 1) >> 3);

        if (lastByte >= bits.Length)
        {
            ArraysThrow.Format(
                $"A validity bitmap of {length} bits at offset {bitOffset} needs {lastByte + 1} " +
                $"bytes; the buffer holds {bits.Length}.");
        }

        Decoders.Canonical.BitmapKernels.Classify(
            bits, bitOffset, length, out bool anySet, out bool anyClear);
        return (anySet, anyClear) switch
        {
            (true, true) => ValidityBitmapShape.Mixed,
            (true, false) => ValidityBitmapShape.AllSet,
            _ => ValidityBitmapShape.AllClear,
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowChildCount(int actual, int min, int max, string encodingId) =>
        throw new VortexFormatException(
            min == max
                ? $"{encodingId} requires exactly {min} children; this node has {actual}."
                : $"{encodingId} requires {min} to {max} children; this node has {actual}.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowBufferCount(int actual, int expected, string encodingId) =>
        throw new VortexFormatException(
            $"{encodingId} requires exactly {expected} buffers; this node has {actual}.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowLength(ulong value, string what) =>
        throw new VortexFormatException(
            $"{what} is {value}, which does not fit a 32-bit length.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowLength(ulong value, string encodingId, string what) =>
        throw new VortexFormatException(
            $"{encodingId} {what} is {value}, which does not fit a 32-bit length.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowOverBatch(long ceiling) =>
        throw new VortexFormatException(
            $"The batch would materialize more than the {ceiling}-byte " +
            "ceiling of VortexOpenOptions.MaxBatchDecompressedBytes.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowMultiply(int a, int b, string what) =>
        throw new VortexFormatException(
            $"{what} would need {(long)a * b} bytes ({a} x {b}), which does not fit a 32-bit length.");
}

/// <summary>Which rows of its children a decode asks for (<see cref="ArrayDecodeContext.DecodeChildRows"/>).</summary>
internal enum ChildRows : byte
{
    /// <summary>Every row.</summary>
    Whole,

    /// <summary>A contiguous range.</summary>
    Range,

    /// <summary>The rows a selection names.</summary>
    Selected,
}

/// <summary>The three shapes a validity bitmap can collapse to.</summary>
internal enum ValidityBitmapShape : byte
{
    /// <summary>Every bit in range is zero: the array is all null.</summary>
    AllClear = 0,

    /// <summary>Every bit in range is one: the array has no nulls.</summary>
    AllSet = 1,

    /// <summary>Both values occur; the bitmap must be kept.</summary>
    Mixed = 2,
}
