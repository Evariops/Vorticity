using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// A built-in aggregate over a fixed-width column: each block is read in the form it arrives in,
/// a constant as one weighted value, a run-end block a weighted value per run, a dictionary block a
/// weighted value per distinct code, and a canonical block through the dense kernels.
/// </summary>
internal sealed class FixedSlot<TValue, TState, TOp, TResult> : RecordSlot<TState, TResult>, IMeanSlot
    where TValue : unmanaged
    where TOp : struct, IValueOp<TValue, TState>
{
    private readonly StorageKind _kind;
    private readonly Func<TState, TResult> _finish;
    private readonly TState _seed;
    private readonly TOp _op;

    // Whether the groups start from a seed no row holds, which then says that a group met no value.
    private readonly bool _seeded;
    private ValuesCache<TValue> _values;
    private MaskCache _rows;
    private ScratchBlock<int> _counts;

    // The windows an exact float sum folds a row at a time from now on, the last window's groups mostly at
    // tops of their own: the window's top then missed them, and the branch between the two paths, taken at
    // random, cost more than it saved (a hundred groups of ranges of their own ×1.13).
    private int _ownTops;

    /// <summary>The windows an exact float sum whose groups sat at tops of their own folds a row at a time before it tries the window's top again.</summary>
    private const int OwnTopWindows = 8;

    internal FixedSlot(StorageKind kind, Func<TState, TResult> finish)
        : this(kind, finish, default(TOp))
    {
    }

    /// <summary>A slot whose op holds what the run fixed for every group, as a variance its center.</summary>
    internal FixedSlot(StorageKind kind, Func<TState, TResult> finish, TOp op)
        : this(kind, finish, op.Seed(), op)
    {
    }

    /// <summary>A slot whose groups start from <paramref name="seed"/>: a value no row holds, for an extreme that keeps no flag.</summary>
    internal FixedSlot(StorageKind kind, Func<TState, TResult> finish, TState seed)
        : this(kind, finish, seed, default) =>
        _seeded = true;

    private FixedSlot(StorageKind kind, Func<TState, TResult> finish, TState seed, TOp op)
    {
        _kind = kind;
        _finish = finish;
        _seed = seed;
        _op = op;
    }

    /// <summary>
    /// Whether the answer is the state converted with an overflow check, <c>TResult.CreateChecked</c>: the
    /// state itself when it is the answer's type, which the results then copy with no call a group.
    /// </summary>
    internal bool Checked { get; init; }

    internal override TState Seed => _seed;

    /// <summary>The values widened, the masks joined and the dictionary's counts, back to the pool.</summary>
    private protected override void ReleaseScratch()
    {
        _values.Release();
        _rows.Release();
        Scratch.Return(ref _counts);
    }

    internal override void StepRange(in BatchInput input, int start, int end, int group)
    {
        TOp op = _op;
        ref TState state = ref State(group);
        CanonicalArena arena = input.Arena;
        int node = input.Node;
        switch (FixedReader.EncodingOf(arena, node, _kind))
        {
            case ColumnEncoding.Constant:
            {
                int count = RowMasks.Count(_rows.And(input, input.Selection, ArenaWords.Validity(arena, node)), start, end);
                if (count > 0)
                {
                    op.AddWeighted(ref state, FixedReader.Constant<TValue>(arena, node, _kind), count);
                }

                return;
            }

            case ColumnEncoding.RunEnd:
            {
                int runs = EncodedForms.RunEnd(arena, node, out ReadOnlySpan<uint> ends);
                ReadOnlySpan<TValue> values = _values.Of(arena, input.Batch, runs, _kind, out ReadOnlySpan<ulong> valid);
                ReadOnlySpan<ulong> rows = _rows.And(input, input.Selection, ArenaWords.Validity(arena, node));
                int r = Runs.FirstEndingAfter(ends, start);
                int runStart = r == 0 ? 0 : (int)ends[r - 1];
                for (; r < ends.Length && runStart < end; r++)
                {
                    int runEnd = Math.Min((int)ends[r], input.Rows);
                    if (StorageValues.IsValid(valid, r))
                    {
                        int count = RowMasks.Count(rows, Math.Max(runStart, start), Math.Min(runEnd, end));
                        if (count > 0)
                        {
                            op.AddWeighted(ref state, values[r], count);
                        }
                    }

                    runStart = runEnd;
                }

                return;
            }

            case ColumnEncoding.Dictionary:
            {
                int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
                ReadOnlySpan<TValue> dictionary = _values.Of(arena, input.Batch, entries, _kind, out ReadOnlySpan<ulong> valid);
                FoldCodes(in op, ref state, codes, dictionary, valid, _rows.And(input, input.Selection, ArenaWords.Validity(arena, node)), start, end);
                return;
            }

            default:
            {
                ReadOnlySpan<TValue> values = _values.Of(arena, input.Batch, node, _kind, out ReadOnlySpan<ulong> valid);
                Accumulate(in op, ref state, values, _rows.And(input, input.Selection, valid), start, end);
                return;
            }
        }
    }

    /// <summary>
    /// Folds the rows of [start, end) the mask holds, of a dictionary block: a value a row when the
    /// range has fewer rows than the dictionary has values, a weighted value per code met otherwise.
    /// </summary>
    private void FoldCodes(
        in TOp op, ref TState state, ReadOnlySpan<uint> codes, ReadOnlySpan<TValue> dictionary, ReadOnlySpan<ulong> valid, ReadOnlySpan<ulong> rows, int start, int end)
    {
        if (end - start < dictionary.Length)
        {
            // Fewer rows than distinct values: counting per code would cost more than it saves.
            RowCursor few = new RowCursor(rows, start, end);
            while (few.Next(out int row))
            {
                int code = (int)codes[row];
                if (StorageValues.IsValid(valid, code))
                {
                    op.Add(ref state, dictionary[code]);
                }
            }

            return;
        }

        Scratch.Grow(ref _counts, dictionary.Length);
        Span<int> counts = _counts.AsSpan(0, dictionary.Length);
        counts.Clear();
        RowCursor all = new RowCursor(rows, start, end);
        while (all.Next(out int row))
        {
            counts[(int)codes[row]]++;
        }

        for (int code = 0; code < counts.Length; code++)
        {
            if (counts[code] > 0 && StorageValues.IsValid(valid, code))
            {
                op.AddWeighted(ref state, dictionary[code], counts[code]);
            }
        }
    }

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups)
    {
        TOp op = _op;
        StateView<TState> states = States;
        CanonicalArena arena = input.Arena;
        int node = input.Node;
        switch (FixedReader.EncodingOf(arena, node, _kind))
        {
            case ColumnEncoding.Constant:
            {
                TValue value = FixedReader.Constant<TValue>(arena, node, _kind);
                RowCursor rows = new RowCursor(_rows.And(input, input.Selection, ArenaWords.Validity(arena, node)), input.Start, input.End);
                while (rows.Next(out int row))
                {
                    op.Add(ref states[groups[row]], value);
                }

                return;
            }

            case ColumnEncoding.Dictionary:
            {
                int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
                ReadOnlySpan<TValue> dictionary = _values.Of(arena, input.Batch, entries, _kind, out ReadOnlySpan<ulong> valid);
                RowCursor rows = new RowCursor(_rows.And(input, input.Selection, ArenaWords.Validity(arena, node)), input.Start, input.End);
                while (rows.Next(out int row))
                {
                    int code = (int)codes[row];
                    if (StorageValues.IsValid(valid, code))
                    {
                        op.Add(ref states[groups[row]], dictionary[code]);
                    }
                }

                return;
            }

            default:
            {
                ReadOnlySpan<TValue> values = _values.Of(arena, input.Batch, node, _kind, out ReadOnlySpan<ulong> valid);
                ReadOnlySpan<ulong> mask = _rows.And(input, input.Selection, valid);
                if (mask.IsEmpty)
                {
                    // An exact float sum: the extractors of the window's top held in registers, unless the
                    // last window's groups sat at tops of their own (IndexedSum.Fold).
                    if (typeof(TState) == typeof(IndexedSum) && typeof(TValue) == typeof(double))
                    {
                        if (_ownTops == 0)
                        {
                            int added = IndexedSum.Fold(Unsafe.As<StateView<TState>, StateView<IndexedSum>>(ref states), groups, MemoryMarshal.Cast<TValue, double>(values), input.Start, input.End);
                            _ownTops = added > (input.End - input.Start) / 4 ? OwnTopWindows : 0;
                            return;
                        }

                        _ownTops--;
                    }

                    // Every row and no null: a loop with nothing but the fold, the cursor's test of its mask
                    // out of it; with no branch on the values while the groups have seen few rows.
                    if (input.Settled)
                    {
                        for (int row = input.Start; row < input.End; row++)
                        {
                            op.Add(ref states[groups[row]], values[row]);
                        }
                    }
                    else
                    {
                        for (int row = input.Start; row < input.End; row++)
                        {
                            op.AddSelected(ref states[groups[row]], values[row]);
                        }
                    }

                    return;
                }

                RowCursor rows = new RowCursor(mask, input.Start, input.End);
                while (rows.Next(out int row))
                {
                    op.Add(ref states[groups[row]], values[row]);
                }

                return;
            }
        }
    }

    // An exact float sum folds its own pass, its split held to one top (IndexedSum.Fold), rather than carry
    // a count through IndexedSum.Add, a value at a time.
    internal override bool CarriesCount => typeof(TState) != typeof(IndexedSum);

    internal override bool StepRowsCounted(in BatchInput input, ReadOnlySpan<int> groups, AggregateSlot count) => count switch
    {
        CountSlot<uint> narrow => StepCounted(in input, groups, narrow.Counts),
        CountSlot<long> wide => StepCounted(in input, groups, wide.Counts),
        _ => false,
    };

    /// <summary>The window's rows folded and counted in one pass: every row selected, a column of values read whole, none null.</summary>
    /// <remarks>
    /// Compiled fully optimized at once, without the tiers and their profile. Tiered, its loop ran in the code the
    /// runtime compiles for a loop already running, at every call: in 200 questions of one process the method was
    /// never compiled again. With <see cref="FixedKeys{TValue}.Numbers"/> it kept a count and sum by 10³ keys at
    /// 10 ms a question instead of 7, for the first ten to forty questions of a process.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool StepCounted<TCount>(in BatchInput input, ReadOnlySpan<int> groups, StateView<TCount> counts)
        where TCount : unmanaged, IBinaryInteger<TCount>
    {
        CanonicalArena arena = input.Arena;
        int node = input.Node;
        if (RuntimeHelpers.IsReferenceOrContainsReferences<TState>() || !input.Selection.IsEmpty
            || FixedReader.EncodingOf(arena, node, _kind) is ColumnEncoding.Constant or ColumnEncoding.Dictionary)
        {
            return false;
        }

        ReadOnlySpan<TValue> values = _values.Of(arena, input.Batch, node, _kind, out ReadOnlySpan<ulong> valid);
        if (!_rows.And(input, input.Selection, valid).IsEmpty)
        {
            return false;
        }

        // Both states in one record, the count's beside the sum's: a row's record reached once, its
        // start checked, the rows' groups and values read within the window the batch holds.
        TOp op = _op;
        StateView<TState> states = States;
        nint state = states.Offset;
        nint count = counts.Offset;
        ref int groupOf = ref MemoryMarshal.GetReference(groups);
        ref TValue valueOf = ref MemoryMarshal.GetReference(values);
        if (input.Settled)
        {
            for (int row = input.Start; row < input.End; row++)
            {
                ref byte record = ref states.Record(Unsafe.Add(ref groupOf, row));
                op.Add(ref Unsafe.As<byte, TState>(ref Unsafe.AddByteOffset(ref record, state)), Unsafe.Add(ref valueOf, row));
                Unsafe.As<byte, TCount>(ref Unsafe.AddByteOffset(ref record, count))++;
            }
        }
        else
        {
            for (int row = input.Start; row < input.End; row++)
            {
                ref byte record = ref states.Record(Unsafe.Add(ref groupOf, row));
                op.AddSelected(ref Unsafe.As<byte, TState>(ref Unsafe.AddByteOffset(ref record, state)), Unsafe.Add(ref valueOf, row));
                Unsafe.As<byte, TCount>(ref Unsafe.AddByteOffset(ref record, count))++;
            }
        }

        return true;
    }

    internal override bool StepRowsPaired(in BatchInput input, ReadOnlySpan<int> groups, AggregateSlot twin, in BatchInput twinInput)
    {
        if (twin is not FixedSlot<TValue, TState, TOp, TResult> other || RuntimeHelpers.IsReferenceOrContainsReferences<TState>()
            || Bound is not { } records || !ReferenceEquals(records, other.Bound) || !input.Selection.IsEmpty || !twinInput.Selection.IsEmpty
            || FixedReader.EncodingOf(input.Arena, input.Node, _kind) is ColumnEncoding.Constant or ColumnEncoding.Dictionary
            || FixedReader.EncodingOf(twinInput.Arena, twinInput.Node, other._kind) is ColumnEncoding.Constant or ColumnEncoding.Dictionary)
        {
            return false;
        }

        ReadOnlySpan<TValue> values = _values.Of(input.Arena, input.Batch, input.Node, _kind, out ReadOnlySpan<ulong> valid);
        ReadOnlySpan<TValue> twinValues = other._values.Of(twinInput.Arena, twinInput.Batch, twinInput.Node, other._kind, out ReadOnlySpan<ulong> twinValid);
        if (!_rows.And(input, input.Selection, valid).IsEmpty || !other._rows.And(twinInput, twinInput.Selection, twinValid).IsEmpty)
        {
            return false;
        }

        // Both states in one record: a row's group read once, its record reached once, each value read
        // from its own column.
        TOp op = _op;
        TOp twinOp = other._op;
        StateView<TState> states = States;
        nint state = states.Offset;
        nint twinState = other.States.Offset;
        ref int groupOf = ref MemoryMarshal.GetReference(groups);
        ref TValue valueOf = ref MemoryMarshal.GetReference(values);
        ref TValue twinOf = ref MemoryMarshal.GetReference(twinValues);
        if (input.Settled)
        {
            for (int row = input.Start; row < input.End; row++)
            {
                ref byte record = ref states.Record(Unsafe.Add(ref groupOf, row));
                op.Add(ref Unsafe.As<byte, TState>(ref Unsafe.AddByteOffset(ref record, state)), Unsafe.Add(ref valueOf, row));
                twinOp.Add(ref Unsafe.As<byte, TState>(ref Unsafe.AddByteOffset(ref record, twinState)), Unsafe.Add(ref twinOf, row));
            }
        }
        else
        {
            for (int row = input.Start; row < input.End; row++)
            {
                ref byte record = ref states.Record(Unsafe.Add(ref groupOf, row));
                op.AddSelected(ref Unsafe.As<byte, TState>(ref Unsafe.AddByteOffset(ref record, state)), Unsafe.Add(ref valueOf, row));
                twinOp.AddSelected(ref Unsafe.As<byte, TState>(ref Unsafe.AddByteOffset(ref record, twinState)), Unsafe.Add(ref twinOf, row));
            }
        }

        return true;
    }

    /// <summary>
    /// A run-end or a constant column folds a range as a weighted value per run it overlaps, where
    /// its rows would expand the column first: ranges however short. A dictionary or a canonical
    /// one costs a value per row either way, and a range of a few rows its setup on top.
    /// </summary>
    internal override bool FoldsRanges(in BatchInput input) =>
        FixedReader.EncodingOf(input.Arena, input.Node, _kind) is ColumnEncoding.RunEnd or ColumnEncoding.Constant;

    internal override void StepRanges(in BatchInput input, GroupRanges ranges)
    {
        TOp op = _op;
        StateView<TState> states = States;
        CanonicalArena arena = input.Arena;
        int node = input.Node;
        ReadOnlySpan<int> starts = ranges.Starts;
        ReadOnlySpan<int> ends = ranges.Ends;
        ReadOnlySpan<int> groups = ranges.Groups;
        switch (FixedReader.EncodingOf(arena, node, _kind))
        {
            case ColumnEncoding.Constant:
            {
                TValue value = FixedReader.Constant<TValue>(arena, node, _kind);
                ReadOnlySpan<ulong> rows = _rows.And(input, input.Selection, ArenaWords.Validity(arena, node));
                for (int r = 0; r < starts.Length; r++)
                {
                    int count = RowMasks.Count(rows, starts[r], ends[r]);
                    if (count > 0)
                    {
                        op.AddWeighted(ref states[groups[r]], value, count);
                    }
                }

                return;
            }

            case ColumnEncoding.RunEnd:
            {
                // The value's runs and the key's ranges both ascend: walked together, each range
                // folds the runs it overlaps, a weighted value each.
                int runs = EncodedForms.RunEnd(arena, node, out ReadOnlySpan<uint> runEnds);
                ReadOnlySpan<TValue> values = _values.Of(arena, input.Batch, runs, _kind, out ReadOnlySpan<ulong> valid);
                ReadOnlySpan<ulong> rows = _rows.And(input, input.Selection, ArenaWords.Validity(arena, node));
                int run = 0;
                int runStart = 0;
                for (int r = 0; r < starts.Length; r++)
                {
                    int start = starts[r];
                    int end = ends[r];
                    while (run < runEnds.Length && (int)runEnds[run] <= start)
                    {
                        runStart = (int)runEnds[run++];
                    }

                    ref TState state = ref states[groups[r]];
                    int at = run;
                    int atStart = runStart;
                    for (; at < runEnds.Length && atStart < end; at++)
                    {
                        int atEnd = Math.Min((int)runEnds[at], input.Rows);
                        if (StorageValues.IsValid(valid, at))
                        {
                            int count = RowMasks.Count(rows, Math.Max(atStart, start), Math.Min(atEnd, end));
                            if (count > 0)
                            {
                                op.AddWeighted(ref state, values[at], count);
                            }
                        }

                        atStart = atEnd;
                    }
                }

                return;
            }

            case ColumnEncoding.Dictionary:
            {
                int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
                ReadOnlySpan<TValue> dictionary = _values.Of(arena, input.Batch, entries, _kind, out ReadOnlySpan<ulong> valid);
                ReadOnlySpan<ulong> rows = _rows.And(input, input.Selection, ArenaWords.Validity(arena, node));
                for (int r = 0; r < starts.Length; r++)
                {
                    FoldCodes(in op, ref states[groups[r]], codes, dictionary, valid, rows, starts[r], ends[r]);
                }

                return;
            }

            default:
            {
                ReadOnlySpan<TValue> values = _values.Of(arena, input.Batch, node, _kind, out ReadOnlySpan<ulong> valid);
                ReadOnlySpan<ulong> rows = _rows.And(input, input.Selection, valid);
                for (int r = 0; r < starts.Length; r++)
                {
                    Accumulate(in op, ref states[groups[r]], values, rows, starts[r], ends[r]);
                }

                return;
            }
        }
    }

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        TOp op = _op;
        StateView<TState> states = States;
        StateView<TState> others = StatesOf(other);
        for (int i = 0; i < from.Length; i++)
        {
            op.Merge(ref states[into[i]], in others[from[i]]);
        }
    }

    /// <summary>Each row of states through the op, which merges it as its values would have folded.</summary>
    internal override bool StepStates(in StateInput input, ReadOnlySpan<ulong> selection, ReadOnlySpan<int> groups)
    {
        TOp op = _op;
        StateView<TState> states = States;
        if (selection.IsEmpty)
        {
            for (int row = 0; row < groups.Length; row++)
            {
                if (!op.FoldState(ref states[groups[row]], in input, row))
                {
                    return false;
                }
            }

            return true;
        }

        RowCursor cursor = new RowCursor(selection, 0, groups.Length);
        while (cursor.Next(out int row))
        {
            if (!op.FoldState(ref states[groups[row]], in input, row))
            {
                return false;
            }
        }

        return true;
    }

    internal override TResult Result(int group) => _finish(State(group));

    /// <summary>Each group's state through the op, as a row of states holds it; a seeded extreme's seed, which no row holds, as no value.</summary>
    internal override void ExportStates(ReadOnlySpan<int> groups, in StateExport into)
    {
        TOp op = _op;
        StateView<TState> states = States;
        for (int i = 0; i < groups.Length; i++)
        {
            TState state = states[groups[i]];
            if (_seeded && EqualityComparer<TState>.Default.Equals(state, _seed))
            {
                continue;
            }

            if (!op.ExportState(in state, into.Group(i), into.Floats))
            {
                throw new NotSupportedException($"The states of {typeof(TOp).Name} have no form a row of states holds.");
            }
        }
    }

    /// <summary>The answers of <paramref name="groups"/> under one view of the records: a group at a time, each made its view, cost the reader a third of building a million of them.</summary>
    internal override void Results(ReadOnlySpan<int> groups, Span<TResult> into)
    {
        StateView<TState> states = States;
        if (typeof(TState) == typeof(TResult) && Checked)
        {
            // A total of the answer's type: the state as it is, where the delegate cost a call a group.
            for (int i = 0; i < groups.Length; i++)
            {
                TState state = states[groups[i]];
                into[i] = Unsafe.As<TState, TResult>(ref state);
            }

            return;
        }

        Func<TState, TResult> finish = _finish;
        for (int i = 0; i < groups.Length; i++)
        {
            into[i] = finish(states[groups[i]]);
        }
    }

    public double? Mean(int group) => _op.Mean(in State(group));

    public void Means(ReadOnlySpan<int> groups, Span<double?> into)
    {
        StateView<TState> states = States;
        TOp op = _op;
        for (int i = 0; i < groups.Length; i++)
        {
            into[i] = op.Mean(in states[groups[i]]);
        }
    }

    /// <summary>
    /// Folds the rows of [start, end) the mask holds: a run of words of <see cref="WordFold.Dense"/>
    /// rows or more at once, as a dense span where the run is full and selected where it is not; a
    /// value at a time elsewhere.
    /// </summary>
    [SkipLocalsInit]
    internal static void Accumulate(in TOp op, ref TState state, ReadOnlySpan<TValue> values, ReadOnlySpan<ulong> rows, int start, int end)
    {
        if (end <= start)
        {
            return;
        }

        if (rows.IsEmpty)
        {
            op.AddSpan(ref state, values[start..end]);
            return;
        }

        int first = start >> 6;
        int last = (end - 1) >> 6;
        Span<ulong> run = stackalloc ulong[WordFold.Run];
        int count = 0;
        bool full = true;
        for (int w = first; w <= last; w++)
        {
            ulong word = rows[w];
            int baseRow = w << 6;
            if (w == first)
            {
                word &= ulong.MaxValue << (start & 63);
            }

            if (w == last && end - baseRow < 64)
            {
                word &= (1UL << (end - baseRow)) - 1;
            }

            if (values.Length - baseRow >= 64 && BitOperations.PopCount(word) >= WordFold.Dense)
            {
                run[count++] = word;
                full &= word == ulong.MaxValue;
                if (count == WordFold.Run)
                {
                    Fold(in op, ref state, values, run, w + 1 - count, full);
                    count = 0;
                    full = true;
                }

                continue;
            }

            if (count > 0)
            {
                Fold(in op, ref state, values, run[..count], w - count, full);
                count = 0;
                full = true;
            }

            while (word != 0)
            {
                op.Add(ref state, values[baseRow + BitOperations.TrailingZeroCount(word)]);
                word &= word - 1;
            }
        }

        if (count > 0)
        {
            Fold(in op, ref state, values, run[..count], last + 1 - count, full);
        }
    }

    /// <summary>The rows a run of words from word <paramref name="from"/> holds.</summary>
    private static void Fold(in TOp op, ref TState state, ReadOnlySpan<TValue> values, ReadOnlySpan<ulong> run, int from, bool full)
    {
        ReadOnlySpan<TValue> block = values.Slice(from << 6, run.Length << 6);
        if (full)
        {
            op.AddSpan(ref state, block);
        }
        else
        {
            op.AddWords(ref state, block, run);
        }
    }
}

/// <summary>The distinct non-null values of each group, one set for every group of the partition.</summary>
internal sealed class FixedDistinctSlot<TValue> : AggregateSlot<long>, IPairedSlot
    where TValue : unmanaged, IEquatable<TValue>
{
    private readonly StorageKind _kind;
    private DistinctPairs<TValue> _pairs = new DistinctPairs<TValue>();
    private Block<long> _counts;
    private int _groups;
    private ValuesCache<TValue> _values;
    private MaskCache _rows;
    private CodeSet _distinct;

    // The values of a slot of one group alone, a count over the whole scan, where a pair would take
    // its group and its chain for nothing; null for a slot of groups, which holds pairs. Held as bits instead while they
    // are integers close enough together (DistinctBits), the set then empty. The rows the slot read, and the values the set
    // holds when it is judged again whether bits would weigh less.
    private DistinctValues<TValue>? _set;
    private DistinctBits? _bits;
    private long _read;
    private long _judged;

    // The values of each group in a set of its own, by group, when the statistics bound the key to few
    // groups (FewGroups); null for pairs. And the sets of the groups a streaming group by let go,
    // cleared, for those it opens next.
    private DistinctValues<TValue>?[]? _sets;
    private DistinctValues<TValue>[] _spares = [];
    private int _spareCount;

    // The values of the uniform column its first rows foretold (Foretell); 0 before.
    private double _universe;

    // The runs the set of a count over the whole scan went to when its budget held it no more, and the
    // file they lie in, its lane's; null before the first.
    private List<SpillRun>? _runs;
    private SpillFile? _file;

    // The account the pairs and the counts grow under, the query's memory's.
    private TableArrays _account = TableArrays.Uncounted;

    internal FixedDistinctSlot(StorageKind kind) => _kind = kind;

    internal override void Govern(TableArrays account)
    {
        _account = account;
        _pairs.Govern(account);
        _set?.Govern(account);
    }

    /// <summary>The pairs, the sets and the counts back to the account: every query took a lane's pairs new, 122 MB at a million groups.</summary>
    internal override void Release()
    {
        _pairs.Release();
        _set?.Release();
        _bits?.Release();
        _bits = null;
        if (_sets is { } sets)
        {
            for (int g = 0; g < sets.Length; g++)
            {
                sets[g]?.Release();
                sets[g] = null;
            }
        }

        for (int s = 0; s < _spareCount; s++)
        {
            _spares[s].Release();
            _spares[s] = null!;
        }

        _spareCount = 0;
        _account.Return(_counts);
        _counts = default;
        _groups = 0;
        _values.Release();
        _rows.Release();
        _distinct.Release();
    }

    internal override void Ungrouped()
    {
        _set = new DistinctValues<TValue>();
        _set.Govern(_account);
    }

    /// <summary>
    /// Each group's values in a set of its own rather than pairs: a value seen before is found at the
    /// first read, where a pair was found behind a tag and a slot's number, and a value takes its slot
    /// alone, where a pair took its group and its chain too.
    /// </summary>
    internal override void FewGroups() => _sets ??= [];

    /// <summary>
    /// The values a uniform column of <see cref="AggregationPartition.EstimatedValues"/> values makes
    /// from <paramref name="expected"/> rows, reserved in the set: grown by doubling, it placed every value
    /// again at each step, and took new memory each time, a fifth of the distinct users of a scan of 20M
    /// visits at one lane, more than a quarter at fourteen. Values held as bits have their room already.
    /// With a key, the form of the pairs (<see cref="DistinctPairs{TValue}.Foretell"/>).
    /// </summary>
    internal override void Foretell(long rows, long expected, long groups, QueryMemory? memory, int lanes, bool whole)
    {
        if (_set is not { } set || Pairs == 0)
        {
            _pairs.Foretell(rows, expected, groups, memory, lanes);
            if (whole && _set is null && _sets is null)
            {
                _pairs.TryLay(rows, expected, groups, memory, lanes, _counts);
            }

            return;
        }

        double values = AggregationPartition.EstimatedValues(rows, Pairs);
        _universe = values;
        double foretold = double.IsPositiveInfinity(values) ? expected : values * -double.ExpM1(-expected / values);
        long count = (long)Math.Min(foretold, expected);
        if (_bits is not null || count < 2 * set.Count || count > int.MaxValue / 4)
        {
            return;
        }

        // Past what the budget grants every lane at once, the set grows by doubling.
        if (memory is not null && !memory.CanGrow(DistinctValues<TValue>.FootprintOf((int)count) * lanes))
        {
            return;
        }

        set.Reserve((int)count);
    }

    internal override void EnsureGroups(int groups)
    {
        if (groups > _counts.Length)
        {
            TableArrays.Resize(_account, ref _counts, Scratch.Capacity(groups, _counts.Length));
        }

        if (_sets is not null && groups > _sets.Length)
        {
            Array.Resize(ref _sets, Scratch.Capacity(groups, _sets.Length));
        }

        _pairs.EnsureGroups(groups);
        _groups = Math.Max(_groups, groups);
    }

    /// <summary>The set of <paramref name="group"/>'s values, made, or taken from those let go, the first time.</summary>
    private DistinctValues<TValue> SetOf(int group) => _sets![group] ?? NewSet(group);

    private DistinctValues<TValue> NewSet(int group)
    {
        DistinctValues<TValue> set;
        if (_spareCount > 0)
        {
            set = _spares[--_spareCount];
            _spares[_spareCount] = null!;
        }
        else
        {
            set = new DistinctValues<TValue>();
            set.Govern(_account);
        }

        _sets![group] = set;
        return set;
    }

    internal override void StepRange(in BatchInput input, int start, int end, int group)
    {
        CanonicalArena arena = input.Arena;
        int node = input.Node;
        switch (FixedReader.EncodingOf(arena, node, _kind))
        {
            case ColumnEncoding.Constant:
                if (RowMasks.Count(_rows.And(input, input.Selection, ArenaWords.Validity(arena, node)), start, end) > 0)
                {
                    Add(group, FixedReader.Constant<TValue>(arena, node, _kind));
                }

                return;

            case ColumnEncoding.RunEnd:
            {
                int runs = EncodedForms.RunEnd(arena, node, out ReadOnlySpan<uint> ends);
                ReadOnlySpan<TValue> values = _values.Of(arena, input.Batch, runs, _kind, out ReadOnlySpan<ulong> valid);
                ReadOnlySpan<ulong> rows = _rows.And(input, input.Selection, ArenaWords.Validity(arena, node));
                int r = Runs.FirstEndingAfter(ends, start);
                int runStart = r == 0 ? 0 : (int)ends[r - 1];
                Span<TValue> gathered = stackalloc TValue[Gathering];
                int count = 0;
                for (; r < ends.Length && runStart < end; r++)
                {
                    int runEnd = Math.Min((int)ends[r], input.Rows);
                    if (StorageValues.IsValid(valid, r) && RowMasks.Count(rows, Math.Max(runStart, start), Math.Min(runEnd, end)) > 0)
                    {
                        Gather(gathered, ref count, values[r], group);
                    }

                    runStart = runEnd;
                }

                AddMany(group, gathered[..count]);
                return;
            }

            case ColumnEncoding.Dictionary:
            {
                int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
                ReadOnlySpan<TValue> dictionary = _values.Of(arena, input.Batch, entries, _kind, out ReadOnlySpan<ulong> valid);
                ReadOnlySpan<ulong> rows = _rows.And(input, input.Selection, ArenaWords.Validity(arena, node));
                if (end - start < dictionary.Length)
                {
                    FewCodes(codes, rows, start, end, group, dictionary, valid);
                }
                else
                {
                    ManyCodes(codes, rows, start, end, group, dictionary, valid);
                }

                return;
            }

            default:
            {
                ReadOnlySpan<TValue> values = _values.Of(arena, input.Batch, node, _kind, out ReadOnlySpan<ulong> valid);
                ReadOnlySpan<ulong> kept = _rows.And(input, input.Selection, valid);
                if (kept.IsEmpty)
                {
                    for (; start < end; start += Chunk)
                    {
                        AddMany(group, values[start..Math.Min(end, start + Chunk)]);
                    }

                    return;
                }

                Gathered(new RowCursor(kept, start, end), values, [], group);
                return;
            }
        }
    }

    /// <summary>The rows added at a time: the values of a chunk judged, then added, in the first level of cache.</summary>
    private const int Chunk = 2_048;

    /// <summary>The rows of a selection gathered at a time, their groups and values on the stack.</summary>
    private const int Gathering = 256;

    /// <summary>
    /// The values of <paramref name="rows"/>, each to the group <paramref name="groups"/> gives its row, or all to
    /// <paramref name="group"/> when it is empty: <see cref="Gathering"/> rows gathered at a time, then added together.
    /// </summary>
    [SkipLocalsInit]
    private void Gathered(RowCursor rows, ReadOnlySpan<TValue> values, ReadOnlySpan<int> groups, int group)
    {
        Span<TValue> gathered = stackalloc TValue[Gathering];
        Span<int> of = stackalloc int[Gathering];
        bool more = true;
        while (more)
        {
            int count = 0;
            while (count < Gathering && (more = rows.Next(out int row)))
            {
                gathered[count] = values[row];
                of[count++] = groups.IsEmpty ? group : groups[row];
            }

            if (groups.IsEmpty)
            {
                AddMany(group, gathered[..count]);
            }
            else
            {
                _pairs.AddMany(of[..count], gathered[..count], _counts);
            }
        }
    }

    /// <summary>Puts <paramref name="value"/>, <paramref name="group"/>'s, among the <paramref name="count"/> of <paramref name="gathered"/>, which are added first when it is full.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Gather(Span<TValue> gathered, ref int count, TValue value, int group)
    {
        if (count == gathered.Length)
        {
            AddMany(group, gathered);
            count = 0;
        }

        gathered[count++] = value;
    }

    /// <summary>Adds <paramref name="values"/> to <paramref name="group"/>: to the pairs, to its set, or to the values of a slot of one group.</summary>
    private void AddMany(int group, ReadOnlySpan<TValue> values)
    {
        if (_sets is null)
        {
            if (_set is null)
            {
                _pairs.AddMany(group, values, _counts);
            }
            else
            {
                _counts[group] += AddAll(values);
            }

            return;
        }

        _counts[group] += SetOf(group).AddMany(values);
    }

    /// <summary>Adds <paramref name="values"/> to a slot of one group: as bits while they weigh less than the set would, to the set otherwise; those that were new.</summary>
    private long AddAll(ReadOnlySpan<TValue> values)
    {
        DistinctValues<TValue> set = _set!;
        _read += values.Length;
        if (IntegerValues.Are<TValue>() && !values.IsEmpty && set.Count >= _judged)
        {
            (long least, long most) = IntegerValues.Extremes(values);
            if (Covers(least, most))
            {
                return _bits!.Add(0, values);
            }
        }

        return set.AddMany(values);
    }

    /// <summary>
    /// Whether bits hold the values of a slot of one group and cover those from <paramref name="least"/> to
    /// <paramref name="most"/>: from the first ones, or once the set weighs more than they would; when not, the set holds
    /// them, judged again at twice its values.
    /// </summary>
    private bool Covers(long least, long most)
    {
        DistinctValues<TValue> set = _set!;
        if (_bits is { } held)
        {
            if (held.TryCover(1, least, most, DistinctBits.Allowed(_read, DistinctValues<TValue>.FootprintOf((int)Math.Min(held.Count, int.MaxValue / 4)))))
            {
                return true;
            }

            Unpack();
            _judged = 2 * _set!.Count;
            return false;
        }

        if (set.Count > 0)
        {
            (long low, long high) = set.Extremes();
            least = Math.Min(least, low);
            most = Math.Max(most, high);
        }

        DistinctBits bits = new DistinctBits(_account);
        if (!bits.TryCover(1, least, most, DistinctBits.Allowed(_read, set.Footprint)))
        {
            _judged = 2 * set.Count;
            return false;
        }

        if (set.Count > 0)
        {
            set.AddTo(bits);
            Renew();
        }

        _bits = bits;
        _judged = 0;
        return true;
    }

    /// <summary>
    /// The values of a slot of one group held as bits made its set, taken past the query's budget where it does not hold
    /// it: the lane then writes it to its scratch at the next batch.
    /// </summary>
    private void Unpack()
    {
        if (_bits is not { } bits)
        {
            return;
        }

        _bits = null;
        DistinctValues<TValue> set = _set!;
        set.Reserve((int)Math.Min(bits.Count, int.MaxValue / 4), overdraw: true);
        long low = bits.Low;
        ReadOnlySpan<ulong> words = bits.Words;
        for (int w = 0; w < words.Length; w++)
        {
            for (ulong word = words[w]; word != 0; word &= word - 1)
            {
                set.Add(IntegerValues.Of<TValue>(low + ((long)w << 6) + BitOperations.TrailingZeroCount(word)));
            }
        }

        bits.Release();
    }

    /// <summary>The set of a slot of one group let go, its slots given back, and a new one made.</summary>
    private void Renew()
    {
        _set!.Release();
        _set = new DistinctValues<TValue>();
        _set.Govern(_account);
    }

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups)
    {
        if (_set is not null)
        {
            StepRange(input, input.Start, input.End, 0);
            return;
        }

        CanonicalArena arena = input.Arena;
        int node = input.Node;
        if (FixedReader.EncodingOf(arena, node, _kind) == ColumnEncoding.Dictionary)
        {
            Coded(input, groups);
            return;
        }

        ReadOnlySpan<TValue> values = _values.Of(arena, input.Batch, node, _kind, out ReadOnlySpan<ulong> validity);
        ReadOnlySpan<ulong> kept = _rows.And(input, input.Selection, validity);
        if (_sets is not null)
        {
            RowCursor rows = new RowCursor(kept, input.Start, input.End);
            while (rows.Next(out int row))
            {
                Add(groups[row], values[row]);
            }

            return;
        }

        if (kept.IsEmpty)
        {
            for (int start = input.Start; start < input.End; start += Chunk)
            {
                int end = Math.Min(input.End, start + Chunk);
                _pairs.AddMany(groups[start..end], values[start..end], _counts);
            }

            return;
        }

        Gathered(new RowCursor(kept, input.Start, input.End), values, groups, 0);
    }

    /// <summary>The rows of a dictionary block, each its group's value through its code.</summary>
    [SkipLocalsInit]
    private void Coded(in BatchInput input, ReadOnlySpan<int> groups)
    {
        CanonicalArena arena = input.Arena;
        int entries = EncodedForms.Dictionary(arena, input.Node, out ReadOnlySpan<uint> codes);
        ReadOnlySpan<TValue> dictionary = _values.Of(arena, input.Batch, entries, _kind, out ReadOnlySpan<ulong> valid);
        RowCursor rows = new RowCursor(_rows.And(input, input.Selection, ArenaWords.Validity(arena, input.Node)), input.Start, input.End);
        Span<TValue> gathered = stackalloc TValue[Gathering];
        Span<int> of = stackalloc int[Gathering];
        bool more = true;
        while (more)
        {
            int count = 0;
            while (count < Gathering && (more = rows.Next(out int row)))
            {
                int code = (int)codes[row];
                if (StorageValues.IsValid(valid, code))
                {
                    gathered[count] = dictionary[code];
                    of[count++] = groups[row];
                }
            }

            if (_sets is null)
            {
                _pairs.AddMany(of[..count], gathered[..count], _counts);
                continue;
            }

            for (int i = 0; i < count; i++)
            {
                Add(of[i], gathered[i]);
            }
        }
    }

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        // Every group of the other: its pairs in the order they lie, each to its group's target. Some
        // of them, a part of a parallel merge: their chains alone.
        FixedDistinctSlot<TValue> source = (FixedDistinctSlot<TValue>)other;
        bool whole = _sets is null && source._sets is null && from.Length == source._groups && Numbers.AreUpto(from);
        if (_set is null && whole && _pairs.TryMergeLaid(source._pairs, into, numbers: default, _counts))
        {
            return;
        }

        Settle();
        source.Settle();
        if (_set is not null)
        {
            if (source._bits is { Count: > 0 } theirs && (_bits is not null || _set.Count == 0))
            {
                _read += source._read;
                if (Covers(theirs.Least, theirs.Most))
                {
                    _counts[0] += _bits!.AddRow(theirs, 0, 0);
                    return;
                }
            }

            Unpack();
            source.Unpack();
            _counts[0] += _set.MergeAll(source._set!);
            return;
        }

        if (whole)
        {
            _pairs.MergeAll(source._pairs, into, _counts);
            return;
        }

        for (int i = 0; i < from.Length; i++)
        {
            _counts[into[i]] += MergeGroup(source, from[i], into[i]);
        }
    }

    /// <summary>
    /// The values of group <paramref name="from"/> of <paramref name="source"/> added to group
    /// <paramref name="into"/>, sets or pairs on either side; the values that were new. A set goes whole
    /// to a group that holds none yet: a streaming group by's range followed into the one before it, let
    /// go right after, whose sets would otherwise be built again value by value, every group of every
    /// range but the first.
    /// </summary>
    private long MergeGroup(FixedDistinctSlot<TValue> source, int from, int into)
    {
        if (source._sets is { } sets)
        {
            if (from >= sets.Length || sets[from] is not { } values)
            {
                return 0;
            }

            if (_sets is { } own && own[into] is null)
            {
                sets[from] = null;
                values.MoveTo(_account);
                own[into] = values;
                return values.Count;
            }

            return _sets is not null ? SetOf(into).MergeAll(values) : values.AddTo(_pairs, into);
        }

        return _sets is not null ? source._pairs.AddTo(SetOf(into), from) : _pairs.MergeGroup(source._pairs, from, into);
    }

    internal override long Result(int group) => _pairs.Laid is null ? _counts[group] : throw PairedParts.Uncounted();

    /// <inheritdoc/>
    internal override void Settle() => _pairs.Settle(_counts);

    /// <inheritdoc/>
    public bool Laid => _pairs.Laid is not null;

    /// <summary>The pairs held; none for a slot of sets by group, which merges in series, group by group, as a streaming group by's ranges follow one another.</summary>
    public long Pairs => _set is { } set ? _bits?.Count ?? set.Count : (_sets is not null ? 0 : _pairs.Count);

    public async Task MergeInPartsAsync(AggregateSlot[] slots, int[][] maps, int groups, int parts, Execution.Spread degree, QueryMemory? memory, CancellationToken cancellationToken)
    {
        if (_set is not null)
        {
            await MergeSetsInPartsAsync(slots, parts, degree, memory, cancellationToken).ConfigureAwait(false);
            return;
        }

        DistinctPairs<TValue>[] all = Array.ConvertAll(slots, static slot => ((FixedDistinctSlot<TValue>)slot)._pairs);
        EnsureGroups(groups);
        await PairedParts.CountAsync(all, null, 0, maps, groups, parts, degree, memory, _counts, cancellationToken).ConfigureAwait(false);
        ReleasePairs(groups);
    }

    /// <summary>The pairs, counted: let go, their arrays given back, a table for <paramref name="groups"/> groups made.</summary>
    private void ReleasePairs(int groups)
    {
        _pairs.Release();
        _pairs = new DistinctPairs<TValue>();
        _pairs.Govern(_account);
        _pairs.EnsureGroups(groups);
    }

    /// <summary>
    /// The values every lane's slot of one group holds as bits counted together, words a part, side by side; false, and the
    /// bits made sets, when a lane holds a set, or when the lanes' values lie so far apart that the words between them
    /// outnumber their own.
    /// </summary>
    private async Task<bool> MergeBitsAsync(AggregateSlot[] slots, int parts, Execution.Spread degree, CancellationToken cancellationToken)
    {
        FixedDistinctSlot<TValue>[] all = Array.ConvertAll(slots, static slot => (FixedDistinctSlot<TValue>)slot);
        DistinctBits[] lanes = Array.ConvertAll(Array.FindAll(all, static lane => lane._bits is { Count: > 0 }), static lane => lane._bits!);
        long least = long.MaxValue;
        long most = long.MinValue;
        long own = 0;
        foreach (DistinctBits lane in lanes)
        {
            least = Math.Min(least, lane.Least);
            most = Math.Max(most, lane.Most);
            own += lane.Stride;
        }

        long low = least & ~63L;
        long words = lanes.Length == 0 ? 0 : ((most | 63) + 1 - low) >> 6;
        if (words > 2 * own || Array.Exists(all, static lane => lane._bits is null && lane._set!.Count > 0))
        {
            await SideBySide.RunAsync(all.Length, p => all[p].Unpack(), degree, cancellationToken).ConfigureAwait(false);
            return false;
        }

        long[] counts = new long[parts];
        await SideBySide.RunAsync(
            parts,
            part =>
            {
                long first = words * part / parts;
                Span<int> rows = stackalloc int[lanes.Length];
                rows.Clear();
                counts[part] = DistinctBits.CountOfAny(lanes, rows, low + (first << 6), (words * (part + 1) / parts) - first);
            },
            degree,
            cancellationToken).ConfigureAwait(false);
        long count = 0;
        foreach (long part in counts)
        {
            count += part;
        }

        _counts[0] = count;
        _bits?.Clear();
        return true;
    }

    /// <summary>
    /// The values of every lane's slot of one group made distinct by parts side by side, a part the
    /// top bits of their hash: a run of homes, which a part's worker walks in every lane's slots, in
    /// order, with nothing placed or cut before.
    /// </summary>
    private async Task MergeSetsInPartsAsync(AggregateSlot[] slots, int parts, Execution.Spread degree, QueryMemory? memory, CancellationToken cancellationToken)
    {
        if (await MergeBitsAsync(slots, parts, degree, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        DistinctValues<TValue>[] all = new DistinctValues<TValue>[slots.Length];
        bool zero = false;
        long most = 0;
        long sum = 0;
        double universe = 0;
        for (int p = 0; p < slots.Length; p++)
        {
            FixedDistinctSlot<TValue> lane = (FixedDistinctSlot<TValue>)slots[p];
            all[p] = lane._set!;
            zero |= all[p].HoldsZero;
            most = Math.Max(most, all[p].Count);
            sum += all[p].Count;
            universe = Math.Max(universe, lane._universe);
        }

        // A part's table reserves its share of the values every lane's make together: a uniform
        // column's, each value in a lane by chance, K (1 - Π (1 - c / K)) of the K the lanes' first rows
        // foretold, all of them when none repeated; with none foretold, the lane that holds the most.
        // Grown by doubling from that lane's share, the parts' tables took a seventh of the cycles of
        // the distinct users of a scan of 20M visits at fourteen lanes.
        double union = most;
        if (double.IsPositiveInfinity(universe))
        {
            union = sum;
        }
        else if (universe > 0)
        {
            double none = 0;
            foreach (DistinctValues<TValue> lane in all)
            {
                none += Math.Log(Math.Max(0, 1 - (lane.Count / universe)));
            }

            union = Math.Clamp(-universe * double.ExpM1(none), most, sum);
        }

        int bits = BitOperations.Log2((uint)parts);
        int share = (int)Math.Min(union / parts, int.MaxValue / 4);
        long[] counts = new long[parts];

        // Each part's table made empty, governed, then given its share: made at its share, its first slots were the
        // table's own, outside the account that would have given them back.
        // A part begins in its query's turn, and is counted to its end whatever its table takes.
        TableArrays tables = TableArrays.OfParts(memory);
        tables.Overdraws = true;
        await PairedParts.InTurnAsync(
            parts,
            static _ => QueryMemory.Chunk,
            part =>
            {
                DistinctValues<TValue> distinct = new DistinctValues<TValue>(skip: bits);
                distinct.Govern(tables);
                try
                {
                    distinct.Reserve(share);
                    foreach (DistinctValues<TValue> lane in all)
                    {
                        distinct.AddPart(lane, part, bits);
                    }

                    counts[part] = distinct.Count;
                }
                finally
                {
                    distinct.Release();
                }
            },
            degree,
            memory,
            cancellationToken).ConfigureAwait(false);

        // The value of zero bits, which no slot holds, once.
        long count = zero ? 1 : 0;
        foreach (long part in counts)
        {
            count += part;
        }

        _counts[0] = count;
        Renew();
    }

    /// <summary>A count by group, in pairs; a streaming group by's sets by group never spill, its groups few.</summary>
    internal override bool SpillsStates => _set is null && _sets is null;

    /// <summary>The pairs forgotten in place, no spare arrays kept beside them as a streaming group by's keep does.</summary>
    internal override void Clear()
    {
        if (_set is not null || _sets is not null)
        {
            Keep([]);
            return;
        }

        _pairs.Clear();
        _counts.AsSpan(0, _groups).Clear();
        _groups = 0;
    }

    /// <summary>The counts of the groups, and their pairs, a new pair a row at most.</summary>
    internal override long GrowthFor(int more) =>
        _set is not null || _sets is not null ? 0 : TableGrowth.Of(_groups, more, _counts.Length, _counts.Length, sizeof(long)) + _pairs.GrowthFor(more, more);

    /// <summary>
    /// The counts of the new groups, and every pair of the other's: a group held here meets values of its
    /// own there, and its pairs may all be new where its group is not.
    /// </summary>
    internal override long GrowthFor(AggregateSlot from, int groups)
    {
        if (_set is not null || _sets is not null)
        {
            return 0;
        }

        FixedDistinctSlot<TValue> source = (FixedDistinctSlot<TValue>)from;
        long counts = TableGrowth.Of(_groups, groups, _counts.Length, _counts.Length, sizeof(long));
        if (Laid && source.Laid)
        {
            // The slabs change hands.
            return counts;
        }

        (long least, long most) = IntegerValues.Are<TValue>() ? source._pairs.Extremes() : (long.MaxValue, long.MinValue);
        return counts + _pairs.GrowthFor(groups, (int)Math.Min(source.Pairs, int.MaxValue), least, most);
    }

    /// <summary>Each group's values, their number first.</summary>
    internal override void WriteStates(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        _pairs.Order();
        foreach (int group in groups)
        {
            int at = buffer.Length;
            buffer.Write(0);
            buffer.Patch(at, _pairs.WriteGroup(group, buffer));
        }
    }

    internal override void ReadStates(ref SpillReader reader, int count)
    {
        EnsureGroups(count);
        for (int group = 0; group < count; group++)
        {
            int values = reader.Read<int>();
            for (int v = 0; v < values; v++)
            {
                Add(group, reader.Read<TValue>());
            }
        }
    }

    internal override bool CountsPairs => _set is null && _sets is null;

    internal override void ReadStates(ref SpillReader reader, int count, PairPass pass)
    {
        if (pass.Whole)
        {
            ReadStates(ref reader, count);
            return;
        }

        EnsureGroups(count);
        for (int group = 0; group < count; group++)
        {
            int values = reader.Read<int>();
            for (int v = 0; v < values; v++)
            {
                TValue value = reader.Read<TValue>();
                if (pass.Keeps(PairPass.Of(value)))
                {
                    Add(group, value);
                }
            }
        }
    }

    internal override void PassDone(bool last)
    {
        if (last)
        {
            ReleasePairs(_groups);
            return;
        }

        _pairs.Clear();
    }

    internal override bool SpillsAlone => _set is not null;

    internal override bool Spilled => _runs is not null;

    internal override long GrowthAhead(int rows) => _bits is null ? _set?.GrowthFor(rows) ?? 0 : 0;

    /// <summary>
    /// The slot's values written to the lane's file: the set's as a run, then the set let go, its slots given back, and a
    /// new one started; those held as bits as one run after the other, through a set of a part of them that weighs no
    /// more than the bits, as whole in one they would weigh many times what the budget refused.
    /// </summary>
    internal override async ValueTask SpillAsync(SpillScope scope, SpillBuffer buffer, CancellationToken cancellationToken)
    {
        if (_bits is not { } bits)
        {
            await SpillAsync(_set!, scope, buffer, cancellationToken).ConfigureAwait(false);
            Renew();
            _judged = 0;
            return;
        }

        // As many values as take half the bits' bytes at least: two hundred and fifty-six runs at most.
        _bits = null;
        int values = (int)Math.Clamp(bits.Footprint / (4 * Unsafe.SizeOf<TValue>()), LeastRun, int.MaxValue / 4);
        DistinctValues<TValue> set = _set!;
        set.Reserve((int)Math.Min(values, bits.Count), overdraw: true);
        for (int w = 0; w < bits.Words.Length; w++)
        {
            for (ulong word = bits.Words[w]; word != 0; word &= word - 1)
            {
                if (set.Count == values)
                {
                    await SpillAsync(set, scope, buffer, cancellationToken).ConfigureAwait(false);
                    set.Clear();
                }

                set.Add(IntegerValues.Of<TValue>(bits.Low + ((long)w << 6) + BitOperations.TrailingZeroCount(word)));
            }
        }

        await SpillAsync(set, scope, buffer, cancellationToken).ConfigureAwait(false);
        bits.Release();
        Renew();
        _judged = 0;
    }

    /// <summary>The least values of a run written from bits.</summary>
    private const int LeastRun = 4_096;

    /// <summary>
    /// The values of <paramref name="set"/> written to the lane's file as a run, section after section, a section the values
    /// whose hash has its top byte, walked in the order the set's slots hold them; no run for no value.
    /// </summary>
    private async ValueTask SpillAsync(DistinctValues<TValue> set, SpillScope scope, SpillBuffer buffer, CancellationToken cancellationToken)
    {
        if (set.Count == 0)
        {
            return;
        }

        SpillFile file = _file ??= scope.NewFile();
        SpillRun run = new SpillRun(file) { Zero = set.HoldsZero };
        buffer.Clear();
        for (int section = 0; section < SpillRun.Sections; section++)
        {
            run.Starts[section] = file.Length + buffer.Length;
            int at = -1;
            while (at != DistinctValues<TValue>.PartDone)
            {
                if (buffer.Full)
                {
                    await file.AppendAsync(buffer.Written, cancellationToken).ConfigureAwait(false);
                    buffer.Clear();
                }

                int copied = set.CopyPart(section, SpillRun.SectionBits, ref at, MemoryMarshal.Cast<byte, TValue>(buffer.Room));
                buffer.Advance(copied * Unsafe.SizeOf<TValue>());
                run.Counts[section] += copied;
            }
        }

        run.Starts[SpillRun.Sections] = file.Length + buffer.Length;
        if (buffer.Length > 0)
        {
            await file.AppendAsync(buffer.Written, cancellationToken).ConfigureAwait(false);
            buffer.Clear();
        }

        (_runs ??= []).Add(run);
        scope.Ran(run.Bytes);
    }

    /// <summary>
    /// The values every lane's runs hold, made distinct part by part, the top bits of their hash: the
    /// lanes' sets written as runs too first, which gives their memory to the parts. Each part a set of
    /// its own, sized by what its sections count, which never doubles; as many parts as make one a
    /// quarter of the room the budget leaves at most, as many at once as half that room holds.
    /// </summary>
    internal override async Task MergeSpilledAsync(AggregateSlot[] lanes, SpillScope scope, Execution.Spread spread, QueryMemory memory, CancellationToken cancellationToken)
    {
        List<SpillRun> runs = [];
        bool zero = false;
        long total = 0;
        SpillBuffer page = SpillBuffer.Writing(memory);
        try
        {
            foreach (AggregateSlot slot in lanes)
            {
                FixedDistinctSlot<TValue> lane = (FixedDistinctSlot<TValue>)slot;
                await lane.SpillAsync(scope, page, cancellationToken).ConfigureAwait(false);

                // What the lane reserved ahead to write its values goes back with them: it folds no more, and a few lanes'
                // would outweigh a small budget before the first part asks for its own.
                lane._account.GiveBackAhead();
                foreach (SpillRun run in lane._runs ?? [])
                {
                    runs.Add(run);
                    zero |= run.Zero;
                    total += run.Entries(0, SpillRun.Sections);
                }
            }
        }
        finally
        {
            page.Release();
        }

        long room = Math.Max(memory.Ceiling / 16, memory.Ceiling - memory.Held);
        int bits = 1;
        while (bits < SpillRun.SectionBits && DistinctValues<TValue>.FootprintOf((int)Math.Min(total >> bits, int.MaxValue / 4)) > room / 4)
        {
            bits++;
        }

        int parts = 1 << bits;
        int degree = spread.Degree;
        long share = DistinctValues<TValue>.FootprintOf((int)Math.Min(total >> bits, int.MaxValue / 4)) + SpillBuffer.PageOf(memory, degree);
        int workers = (int)Math.Clamp(room / 2 / Math.Max(1, share), 1, Math.Max(1, degree));
        long[] counts = new long[parts];
        await SideBySide.RunAsync(
            parts,
            async (part, token) =>
            {
                (int first, int past) = SpillRun.Of(part, bits);
                counts[part] = await CountSectionsAsync(runs, first, past, memory, degree, token).ConfigureAwait(false);
            },
            spread with { Degree = workers },
            cancellationToken).ConfigureAwait(false);

        // The value of zero bits, which no section holds, once.
        long count = zero ? 1 : 0;
        foreach (long part in counts)
        {
            count += part;
        }

        foreach (AggregateSlot slot in lanes)
        {
            FixedDistinctSlot<TValue> lane = (FixedDistinctSlot<TValue>)slot;
            lane._runs = null;
            lane._counts[0] = 0;
        }

        _counts[0] = count;
    }

    /// <summary>
    /// The distinct values of the sections from <paramref name="first"/> to <paramref name="past"/>, a power of two of them, in
    /// every one of <paramref name="runs"/>: in one set when there is the room for it, waited for in the budget's line; in as
    /// many sets one after the other as make each half the one refused otherwise, down to a section's, taken whatever is held.
    /// </summary>
    private static async ValueTask<long> CountSectionsAsync(List<SpillRun> runs, int first, int past, QueryMemory memory, int degree, CancellationToken cancellationToken)
    {
        using MemoryStep step = memory.Step();
        long count = 0;
        int sections = past - first;
        while (first < past)
        {
            long capacity = 0;
            foreach (SpillRun run in runs)
            {
                capacity += run.Entries(first, first + sections);
            }

            // As many values as the sections hold at most: the set never doubles.
            int values = (int)Math.Min(capacity, int.MaxValue / 4);
            long bytes = DistinctValues<TValue>.FootprintOf(values);
            bool held = await step.HoldAsync(bytes, cancellationToken).ConfigureAwait(false);
            if (!held && sections > 1)
            {
                sections /= 2;
                continue;
            }

            if (!held)
            {
                memory.Count(bytes);
            }

            memory.Measure(bytes);
            SpillBuffer buffer = SpillBuffer.Reading(memory, degree);
            try
            {
                DistinctValues<TValue> distinct = new DistinctValues<TValue>(values, skip: SpillRun.SectionBits - BitOperations.Log2((uint)sections));
                foreach (SpillRun run in runs)
                {
                    // A page at a time: the run's stretch of the sections may be long.
                    long offset = run.Starts[first];
                    long end = run.Starts[first + sections];
                    while (offset < end)
                    {
                        int length = (int)Math.Min(buffer.Page, end - offset);
                        await run.File.ReadAsync(offset, buffer.Ensure(length), cancellationToken).ConfigureAwait(false);
                        Add(distinct, buffer.Span(length));
                        offset += length;
                    }
                }

                count += distinct.Count;
                distinct.Release();
            }
            finally
            {
                // The step gives back what it held ahead, which no block drew.
                buffer.Release();
                memory.Measure(-bytes);
                if (!held)
                {
                    memory.Shrink(bytes);
                }
            }

            first += sections;
        }

        return count;
    }

    /// <summary>Adds the values of a page read back.</summary>
    private static void Add(DistinctValues<TValue> distinct, ReadOnlySpan<byte> values)
    {
        foreach (TValue value in MemoryMarshal.Cast<byte, TValue>(values))
        {
            distinct.Add(value);
        }
    }

    /// <summary>The (group, value) pairs, or the values of a slot of one group, or each group's set and those let go, and the counts.</summary>
    internal override long Footprint => (_bits?.Footprint ?? 0) + (_set?.Footprint ?? (_sets is { } sets ? SetBytes(sets) : _pairs.Footprint)) + ((long)_counts.Length * sizeof(long));

    /// <summary>The bytes of the sets of <paramref name="sets"/> and of those let go, at their capacity.</summary>
    private long SetBytes(DistinctValues<TValue>?[] sets)
    {
        long bytes = (long)sets.Length * IntPtr.Size;
        foreach (DistinctValues<TValue>? set in sets)
        {
            bytes += set?.Footprint ?? 0;
        }

        for (int s = 0; s < _spareCount; s++)
        {
            bytes += _spares[s].Footprint;
        }

        return bytes;
    }

    internal override void Keep(ReadOnlySpan<int> groups)
    {
        if (_sets is { } sets)
        {
            // The kept groups' sets move to the front, groups ascending; the others, cleared, wait for
            // the groups to come, their slots at the length they reached.
            int kept = 0;
            for (int g = 0; g < _groups && g < sets.Length; g++)
            {
                DistinctValues<TValue>? set = sets[g];
                sets[g] = null;
                if (kept < groups.Length && groups[kept] == g)
                {
                    sets[kept++] = set;
                }
                else if (set is not null)
                {
                    set.Clear();
                    if (_spareCount == _spares.Length)
                    {
                        Array.Resize(ref _spares, Math.Max(4, 2 * _spares.Length));
                    }

                    _spares[_spareCount++] = set;
                }
            }
        }
        else
        {
            _pairs.Keep(groups);
        }

        for (int i = 0; i < groups.Length; i++)
        {
            _counts[i] = _counts[groups[i]];
        }

        _counts.AsSpan(groups.Length, _groups - groups.Length).Clear();
        _groups = groups.Length;
    }

    /// <summary>The values of a range of fewer rows than its dictionary has codes, each once.</summary>
    /// <remarks>Each walk of a dictionary range is a method of its own, so that neither loop takes its shape from the other.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FewCodes(
        ReadOnlySpan<uint> codes, ReadOnlySpan<ulong> rows, int start, int end, int group, ReadOnlySpan<TValue> dictionary, ReadOnlySpan<ulong> valid)
    {
        Span<TValue> gathered = stackalloc TValue[Gathering];
        int count = 0;
        foreach (int code in _distinct.Few(codes, rows, start, end, dictionary.Length))
        {
            if (StorageValues.IsValid(valid, code))
            {
                Gather(gathered, ref count, dictionary[code], group);
            }
        }

        AddMany(group, gathered[..count]);
    }

    /// <summary>The values of a range as long as its dictionary or longer, each once, in code order.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ManyCodes(
        ReadOnlySpan<uint> codes, ReadOnlySpan<ulong> rows, int start, int end, int group, ReadOnlySpan<TValue> dictionary, ReadOnlySpan<ulong> valid)
    {
        Span<byte> present = _distinct.Table(dictionary.Length);
        RowCursor all = new RowCursor(rows, start, end);
        while (all.Next(out int row))
        {
            present[(int)codes[row]] = 1;
        }

        Span<TValue> gathered = stackalloc TValue[Gathering];
        int count = 0;
        for (int code = 0; code < present.Length; code++)
        {
            if (present[code] != 0 && StorageValues.IsValid(valid, code))
            {
                Gather(gathered, ref count, dictionary[code], group);
            }
        }

        AddMany(group, gathered[..count]);
    }

    private void Add(int group, TValue value)
    {
        if (_set is not null)
        {
            _counts[group] += AddAll(new ReadOnlySpan<TValue>(in value));
        }
        else if (_sets is not null ? SetOf(group).Add(value) : _pairs.Add(group, value))
        {
            _counts[group]++;
        }
    }
}

/// <summary>A value seen by one group.</summary>
/// <remarks>
/// Hashed under seeds drawn once a process (<see cref="KeyHash.Pair"/>), the group the tag: the
/// default hash of a 64-bit value folds its halves together, and a prime bucket count takes an
/// integer's multiples to one bucket, so values could be built to share one run of a table and make
/// every insert a walk of the values before it. Equal values hash alike: every NaN and both zeros of
/// a float are equal, so they are given one pattern of bits first.
/// </remarks>
internal readonly record struct DistinctEntry<TValue>(int Group, TValue Value)
    where TValue : unmanaged, IEquatable<TValue>
{
    /// <summary>The hash of the pair (<paramref name="group"/>, <paramref name="value"/>), for a table that probes linearly: good in its low bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Hash(int group, TValue value)
    {
        (ulong low, ulong high) = KeyWords.Of(value);
        return KeyHash.Pair(low, high, group);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetHashCode() => (int)Hash(Group, Value);
}

/// <summary>A fixed-width value as the words a hash reads.</summary>
internal static class KeyWords
{
    /// <summary>A value's bits as two words, zero-extended, a float's made one pattern per value.</summary>
    /// <remarks>Cast rather than read through a reference, which would take the value through memory before the multiply.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (ulong Low, ulong High) Of<TValue>(TValue value)
        where TValue : unmanaged
    {
        if (typeof(TValue) == typeof(double))
        {
            double d = Unsafe.BitCast<TValue, double>(value);
            return (double.IsNaN(d) ? 0x7FF8_0000_0000_0000UL : d == 0 ? 0 : BitConverter.DoubleToUInt64Bits(d), 0);
        }

        if (typeof(TValue) == typeof(float))
        {
            float f = Unsafe.BitCast<TValue, float>(value);
            return (float.IsNaN(f) ? 0x7FC0_0000U : f == 0 ? 0 : BitConverter.SingleToUInt32Bits(f), 0);
        }

        if (typeof(TValue) == typeof(Half))
        {
            Half h = Unsafe.BitCast<TValue, Half>(value);
            return (Half.IsNaN(h) ? (ushort)0x7E00 : h == Half.Zero ? (ushort)0 : BitConverter.HalfToUInt16Bits(h), 0);
        }

        if (typeof(TValue) == typeof(KeyTuple))
        {
            return Unsafe.BitCast<TValue, KeyTuple>(value).Words();
        }

        if (Unsafe.SizeOf<TValue>() == 32)
        {
            // A decimal of 256 bits: the high words folded into the low ones through a multiply,
            // so that values differing only above bit 127 do not share a chain.
            ref ulong words = ref Unsafe.As<TValue, ulong>(ref value);
            return (words ^ (Unsafe.Add(ref words, 2) * 0x9E3779B97F4A7C15UL), Unsafe.Add(ref words, 1) ^ (Unsafe.Add(ref words, 3) * 0xC2B2AE3D27D4EB4FUL));
        }

        if (Unsafe.SizeOf<TValue>() == 16)
        {
            // Its two words as they lie, the low first: the shift of a UInt128 by 64 stayed a call to its
            // operator, a fiftieth of a group by of uuids.
            Halves halves = Unsafe.BitCast<TValue, Halves>(value);
            return (halves.Low, halves.High);
        }

        return Unsafe.SizeOf<TValue>() switch
        {
            1 => (Unsafe.BitCast<TValue, byte>(value), 0),
            2 => (Unsafe.BitCast<TValue, ushort>(value), 0),
            4 => (Unsafe.BitCast<TValue, uint>(value), 0),
            _ => (Unsafe.BitCast<TValue, ulong>(value), 0),
        };
    }

    /// <summary>A value of sixteen bytes as its two words, the low one first, as a little-endian machine lays them out.</summary>
    private readonly record struct Halves(ulong Low, ulong High);
}
