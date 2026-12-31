using System;
using System.Collections.Generic;
using System.Threading;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Parquet.Reading;

/// <summary>
/// The filter of a scan that reads columns past the filter's: judged on the fields it names as soon as they are decoded, so
/// that the other fields step over the batches it keeps no row of, a page such a run covers whole by its header alone, never
/// decompressed.
/// </summary>
/// <remarks>
/// The truths of a batch are kept until the scan has read it, which then does not evaluate the filter again. One batch is
/// judged at a time, in their order, on whichever thread decoded the filter's fields: the evaluator orders a conjunction by
/// what the batches before taught it.
/// </remarks>
internal sealed class FilterFirst : IDisposable
{
    /// <summary>The share of the last batches, per mille, that must keep a row for the other fields to be read ahead of the filter's answer.</summary>
    private const int Mostly = 500;

    private readonly FilterEvaluator _filter;
    private readonly DType _struct;
    private readonly int[] _children;
    private readonly ScratchBlock<byte>[] _truths = new ScratchBlock<byte>[FieldPipeline.Slots];

    /// <summary>The share of the batches that kept a row, per mille, each batch weighing an eighth; -1 before the first, which sets it.</summary>
    private int _keeping = -1;

    private FilterFirst(VortexExpr filter, DType type, int[] fields, int[] others)
    {
        _filter = new FilterEvaluator(filter);
        _struct = type;
        _children = new int[fields.Length];
        Fields = fields;
        Others = others;
    }

    /// <summary>The batch's fields the filter reads, ascending.</summary>
    internal int[] Fields { get; }

    /// <summary>The batch's other fields, ascending: one at least.</summary>
    internal int[] Others { get; }

    /// <summary>Whether the filter reads the batch's field <paramref name="field"/>.</summary>
    internal bool Reads(int field) => Fields.AsSpan().Contains(field);

    /// <summary>
    /// Whether the last batches mostly kept a row, so that decompressing the other fields' pages before the filter is judged
    /// wastes little. Read by the lanes that decode those fields while another judges.
    /// </summary>
    internal bool MostlyKeeps => Volatile.Read(ref _keeping) >= Mostly;

    /// <summary>
    /// The judge of <paramref name="filter"/> over batches of <paramref name="batch"/>'s fields; null for no filter, for one that names every
    /// field or none, and for one that names a field the batch has not, which the scan's own evaluation answers.
    /// </summary>
    internal static FilterFirst? For(VortexExpr? filter, DType batch, DTypeArena types)
    {
        if (filter is null)
        {
            return null;
        }

        List<FieldExpr> paths = [];
        ScanBuilder.FieldsOf(filter, paths);
        bool[] named = new bool[batch.FieldCount];
        foreach (FieldExpr path in paths)
        {
            int field = batch.IndexOfField(path.SegmentsUtf8[0]);
            if (field < 0)
            {
                return null;
            }

            named[field] = true;
        }

        int count = named.AsSpan().Count(true);
        if (count == 0 || count == named.Length)
        {
            return null;
        }

        int[] fields = new int[count];
        int[] others = new int[named.Length - count];
        int[] names = new int[count];
        DType[] children = new DType[count];
        int at = 0;
        for (int field = 0; field < named.Length; field++)
        {
            if (named[field])
            {
                names[at] = types.InternName(batch.GetFieldNameUtf8(field));
                children[at] = batch.GetField(field);
                fields[at++] = field;
            }
            else
            {
                others[field - at] = field;
            }
        }

        return new FilterFirst(filter, types.Struct(names, children, Nullability.NonNullable), fields, others);
    }

    /// <summary>
    /// Judges the filter over <paramref name="rows"/> rows, whose fields' nodes in <paramref name="arena"/>
    /// <paramref name="nodes"/> holds, a node a field of the batch: whether it keeps one of them, the truths kept in
    /// <paramref name="slot"/> (<see cref="Truths"/>).
    /// </summary>
    internal bool Judge(CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, int slot)
    {
        for (int i = 0; i < _children.Length; i++)
        {
            _children[i] = nodes[Fields[i]];
        }

        int root = arena.AddStruct(_struct, rows, Validity.NonNullable, _children);
        Scratch.Grow(ref _truths[slot], rows);
        Span<byte> truths = _truths[slot].AsSpan(0, rows);
        _filter.Evaluate(arena, root, rows, truths);
        bool keeps = truths.Contains(Trilean.True);
        int share = keeps ? 1000 : 0;
        Volatile.Write(ref _keeping, _keeping < 0 ? share : _keeping + ((share - _keeping) / 8));
        return keeps;
    }

    /// <summary>The truths of the <paramref name="rows"/> rows judged last into <paramref name="slot"/>.</summary>
    internal Span<byte> Truths(int slot, int rows) => _truths[slot].AsSpan(0, rows);

    public void Dispose()
    {
        for (int slot = 0; slot < _truths.Length; slot++)
        {
            Scratch.Return(ref _truths[slot]);
        }
    }
}
