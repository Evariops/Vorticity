using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using Vorticity.Buffers;
using Vorticity.Paging;
using Vorticity.Compute;

namespace Vorticity.Aggregating;

/// <summary>
/// A distribution per group: the buckets of a group's first values, then a <see cref="QuantileSketch"/> past them. The
/// sketches' arrays are counted as they grow, so the query's memory holds them as it holds every other
/// state, and they spill as their buckets. A slot whose answers read their sketches, a quantile's, takes
/// the arrays from its query's account and gives them back as it lets each sketch go; one whose answers are
/// the sketches themselves leaves them to the answers.
/// </summary>
/// <typeparam name="TValue">The column's storage type.</typeparam>
/// <typeparam name="TResult">The answer: the distribution itself, or a quantile of it.</typeparam>
internal sealed class DistributionSlot<TValue, TResult> : SketchSlot<QuantileSketch, int, TResult>
    where TValue : unmanaged, INumberBase<TValue>
{
    /// <summary>
    /// The groups whose sketches a core's cache holds, their windows and all: a value is counted there as it comes. Past
    /// them it waits (<see cref="QuantileSketch.Wait(double)"/>): alike at 100 groups, a quarter faster and more from 200.
    /// </summary>
    private const int SketchesInCache = 128;

    /// <summary>The values a group keeps in line, as codes of four bytes (<see cref="QuantileSketch.CodeOf"/>): those that would wait in its sketch itself.</summary>
    private const int FirstValues = 8;

    private readonly int _bits;
    private readonly Func<QuantileSketch?, TResult> _final;
    private readonly bool _accounted;
    private ScratchBlock<TValue> _values;
    private MaskCache _rows;
    private ScratchBlock<ulong> _clip;

    // The values a filter keeps of a range, compacted.
    private ScratchBlock<TValue> _picked;

    // The row the slot is at, which it goes on from when it is refused room there.
    private int _row;

    /// <param name="bits">The grid's mantissa bits.</param>
    /// <param name="final">A group's answer from its sketch.</param>
    /// <param name="accounted">Whether the answers only read the sketches, which may then take their arrays from the query's account.</param>
    internal DistributionSlot(int bits, Func<QuantileSketch?, TResult> final, bool accounted)
        : base(FirstValues, FirstValues)
    {
        _bits = bits;
        _final = final;
        _accounted = accounted;
    }

    private protected override QuantileSketch New() => new QuantileSketch(_bits, _accounted ? Account : null);

    private protected override QuantileSketch Read(ref SpillReader reader) => QuantileSketch.Read(_bits, ref reader, _accounted ? Account : null);

    /// <inheritdoc/>
    private protected override QuantileSketch Decoded(ReadOnlySpan<byte> encoded)
    {
        QuantileSketch sketch = new QuantileSketch(_bits);
        sketch.MergeEncoded(encoded);
        return sketch;
    }

    private protected override void AddFirsts(QuantileSketch sketch, ReadOnlySpan<int> firsts)
    {
        foreach (int code in firsts)
        {
            _ = sketch.Wait(code);
        }
    }

    private protected override void AddFirst(int group, int first)
    {
        ref byte held = ref Counts[group];
        if (held < FirstValues)
        {
            Firsts[(group * FirstValues) + held++] = first;
            return;
        }

        QuantileSketch sketch = Sketch(group);
        long grown = sketch.Wait(first);
        if (grown != 0)
        {
            Grew(sketch, grown);
        }
    }

    private protected override void EncodeFirsts(ReadOnlySpan<int> firsts, ref QuantileSketch? scratch, IBufferWriter<byte> into) => SketchOf(firsts, ref scratch).Encode(into);

    /// <summary>
    /// The sketch of a group's first values, which takes no array: <paramref name="scratch"/>, made for the first group and
    /// cleared for each next one, unless the answers are the sketches.
    /// </summary>
    private QuantileSketch SketchOf(ReadOnlySpan<int> firsts, ref QuantileSketch? scratch)
    {
        if (scratch is null || !_accounted)
        {
            scratch = new QuantileSketch(_bits);
        }
        else
        {
            scratch.Clear();
        }

        AddFirsts(scratch, firsts);
        return scratch;
    }

    private protected override void Released(QuantileSketch sketch)
    {
        if (_accounted)
        {
            sketch.Release();
        }
    }

        _stepped += rows;
    }

    /// <summary>Lets the sketches go, and gives the slot's buffers back to the pool, which the next query's take.</summary>
    internal override void Release()
    {
        base.Release();
        Scratch.Return(ref _values);
        Scratch.Return(ref _clip);
        Scratch.Return(ref _picked);
        _rows.Release();
    }

    internal override void StepRange(in BatchInput input, int start, int end, int group)
    {
        Weigh();
        _row = start;
        try
        {
            Step(input, start, end, group);
        }
        catch (NoRoomException)
        {
            // The rows before are folded: the batch goes on from there.
            Folded = _row;
            throw;
        }
    }

    private void Step(in BatchInput input, int start, int end, int group)
    {
        ReadOnlySpan<TValue> values = FixedReader.Values(input.Arena, input.Node, StorageKind.Primitive, ref _values, out ReadOnlySpan<ulong> valid);

        // Every row of the range, none of them null: the group's values a block at a time.
        if (input.Selection.IsEmpty && valid.IsEmpty)
        {
            if (end - start <= FirstValues - Counts[group])
            {
                for (; _row < end; _row++)
                {
                    AddOne(group, double.CreateTruncating(values[_row]));
                }
            }
            else if (end > start)
            {
                AddAll(Sketch(group), values[start..end], ref _row);
            }

            return;
        }

        if (start == 0 && end == input.Rows && input.Selection.IsEmpty)
        {
            Step(new Selection(input.Rows), values, valid, start, end, group);
            return;
        }

        try
        {
            Step(RowMasks.Window(input.Selection, input.Rows, start, end, ref _clip), values, valid, start, end, group);
        }
        finally
        {
            RowMasks.Unclip(_clip, start, end);
        }
    }

    /// <summary>Counts the values of <paramref name="rows"/>, of the range from <paramref name="start"/> to <paramref name="end"/>.</summary>
    private void Step(Selection rows, ReadOnlySpan<TValue> values, ReadOnlySpan<ulong> valid, int start, int end, int group)
    {
        if (rows.Count <= FirstValues - Counts[group])
        {
            foreach (int row in rows)
            {
                _row = row;
                if (valid.IsEmpty || (valid[row >> 6] & (1UL << row)) != 0)
                {
                    AddOne(group, double.CreateTruncating(values[row]));
                }
            }
        }
        else if (rows.Count > 0 && valid.IsEmpty && end > start && Unsafe.SizeOf<TValue>() is 1 or 2 or 4 or 8)
        {
            // The rows a filter keeps of the range, none of them null, compacted a register at a time, then counted as a
            // block: a row at a time, through the selection's enumerator and the sketch's checks, cost a question of a
            // percentile by service 30 % of its time (2026-11-02).
            int from = start & ~63;
            Scratch.Grow(ref _picked, rows.Count);
            MaskFilter.Compress(values[from..end], _clip.AsSpan(from >> 6, (end - from + 63) >> 6), _picked.AsSpan(0, rows.Count));
            int taken = 0;
            try
            {
                AddAll(Sketch(group), _picked.AsSpan(0, rows.Count), ref taken);
            }
            catch (NoRoomException)
            {
                // The row of the first value left.
                foreach (int row in rows)
                {
                    if (taken-- == 0)
                    {
                        _row = row;
                        break;
                    }
                }

                throw;
            }
        }
        else if (rows.Count > 0)
        {
            QuantileSketch sketch = Sketch(group);
            long before = sketch.Bytes;
            try
            {
                foreach (int row in rows)
                {
                    if (valid.IsEmpty || (valid[row >> 6] & (1UL << row)) != 0)
                    {
                        _row = row;
                        sketch.Add(double.CreateTruncating(values[row]));
                    }
                }
            }
            finally
            {
                Grew(sketch, sketch.Bytes - before);
            }
        }
    }

    /// <summary>Counts <paramref name="values"/> in <paramref name="sketch"/>, <paramref name="at"/> moved past those it counted, all of them unless it is refused room.</summary>
    private void AddAll(QuantileSketch sketch, ReadOnlySpan<TValue> values, ref int at)
    {
        long before = sketch.Bytes;
        int taken = 0;
        try
        {
            sketch.AddAll(values, ref taken);
        }
        finally
        {
            at += taken;
            Grew(sketch, sketch.Bytes - before);
        }
    }

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups)
    {
        ReadOnlySpan<TValue> values = FixedReader.Values(input.Arena, input.Node, StorageKind.Primitive, ref _values, out ReadOnlySpan<ulong> valid);
        RowCursor rows = new RowCursor(_rows.And(input, input.Selection, valid), input.Start, input.End);
        Weigh();
        _row = input.Start;
        try
        {
            if (Groups <= SketchesInCache)
            {
                Count(values, groups, ref rows);
            }
            else
            {
                Wait(values, groups, ref rows);
            }
        }
        catch (NoRoomException)
        {
            // The rows before are folded: the batch goes on from there.
            Folded = _row;
            throw;
        }
    }

    /// <summary>
    /// Counts each row's value in its group's sketch as it comes. A method of its own, as <see cref="Wait"/> is: in one
    /// method, the loop the first queries did not take was compiled as one that never runs, and took twice as long.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Count(ReadOnlySpan<TValue> values, ReadOnlySpan<int> groups, ref RowCursor rows)
    {
        while (rows.Next(out int row))
        {
            _row = row;
            QuantileSketch sketch = Sketch(groups[row]);
            long more = sketch.Add(double.CreateTruncating(values[row]));
            if (more != 0)
            {
                Grew(sketch, more);
            }
        }
    }

    /// <summary>Leaves each row's value to wait: in line among its group's first, then in its sketch, to be counted there with others.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Wait(ReadOnlySpan<TValue> values, ReadOnlySpan<int> groups, ref RowCursor rows)
    {
        Span<byte> counts = Counts;
        Span<int> firsts = Firsts;
        while (rows.Next(out int row))
        {
            _row = row;
            double value = double.CreateTruncating(values[row]);
            int group = groups[row];
            ref byte held = ref counts[group];
            if (held < FirstValues)
            {
                if (!double.IsNaN(value))
                {
                    firsts[(group * FirstValues) + held++] = QuantileSketch.CodeOf(value, _bits);
                }

                continue;
            }

            QuantileSketch sketch = Sketch(group);
            long more = sketch.Wait(value);
            if (more != 0)
            {
                Grew(sketch, more);
            }
        }
    }

    /// <summary>Counts one value of a group's, the NaN skipped.</summary>
    private void AddOne(int group, double value)
    {
        if (!double.IsNaN(value))
        {
            AddFirst(group, QuantileSketch.CodeOf(value, _bits));
        }
    }

    internal override TResult Result(int group)
    {
        QuantileSketch? scratch = null;
        return Answer(group, ref scratch);
    }

    internal override void Results(ReadOnlySpan<int> groups, Span<TResult> into)
    {
        QuantileSketch? scratch = null;
        for (int i = 0; i < groups.Length; i++)
        {
            into[i] = Answer(groups[i], ref scratch);
        }
    }

    private TResult Answer(int group, ref QuantileSketch? scratch)
    {
        if (Held(group) is { } sketch)
        {
            return _final(sketch.Count > 0 ? sketch : null);
        }

        ReadOnlySpan<int> firsts = FirstsOf(group);
        return _final(firsts.IsEmpty ? null : SketchOf(firsts, ref scratch));
    }

        }

        Stepped(grown, values);
    }
}
