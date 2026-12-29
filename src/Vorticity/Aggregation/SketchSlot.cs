using System;
using System.Buffers;

namespace Vorticity.Aggregating;

/// <summary>A sketch a slot keeps a group's values in: what it holds, its merges, and the words a spill keeps of it.</summary>
/// <typeparam name="TSelf">The sketch.</typeparam>
internal interface IGroupSketch<TSelf>
    where TSelf : class, IGroupSketch<TSelf>
{
    /// <summary>The bytes the sketch holds.</summary>
    long Bytes { get; }

    /// <summary>Merges <paramref name="other"/> into this sketch.</summary>
    void Merge(TSelf other);

    /// <summary>Merges a sketch in the form a table of sketches keeps it into this one.</summary>
    void MergeEncoded(ReadOnlySpan<byte> bytes);

    /// <summary>Writes the sketch as words, which a spill reads back.</summary>
    void Write(Action<long> word);

    /// <summary>Writes the sketch in the form a table of sketches keeps it, which <see cref="MergeEncoded"/> reads.</summary>
    void Encode(IBufferWriter<byte> into);
}

/// <summary>
/// An aggregate whose state is a sketch per group, made at a group's first value: the sketches are counted by the query's
/// memory as they grow, merged from a table of sketches' rows and from other lanes, kept and released with their groups,
/// and spilled as their words.
/// </summary>
/// <typeparam name="TSketch">The sketch.</typeparam>
/// <typeparam name="TResult">The answer.</typeparam>
internal abstract class SketchSlot<TSketch, TResult> : AggregateSlot<TResult>
    where TSketch : class, IGroupSketch<TSketch>
{
    private TSketch?[] _sketches = [];
    private int _groups;
    private long _bytes;
    private TableArrays _account = TableArrays.Uncounted;

    /// <summary>A sketch of no value.</summary>
    private protected abstract TSketch New();

    /// <summary>A sketch a spill keeps as the words <see cref="IGroupSketch{TSelf}.Write"/> wrote, read back.</summary>
    private protected abstract TSketch Read(ref SpillReader reader);

    /// <summary>What a value adds at least to the growth the slot asks for.</summary>
    private protected abstract long ValueBytes { get; }

    /// <summary>What a merge of rows of states grew the sketches by, and the rows it merged.</summary>
    private protected virtual void Stepped(long grown, long rows)
    {
    }

    /// <summary>The account of the slot's query, which its sketches may take their blocks under; the uncounted one outside a query's memory.</summary>
    private protected TableArrays Account => _account;

    /// <summary>
    /// A sketch the slot lets go of, its group released or left out: a slot whose sketches took their arrays from its
    /// account gives them back here; one whose answers hold their sketches keeps them.
    /// </summary>
    private protected virtual void Released(TSketch sketch)
    {
    }

    /// <summary>A group's sketch, made at its first value.</summary>
    internal TSketch Sketch(int group) => _sketches[group] ??= New();

    /// <summary>A group's sketch; null before its first value.</summary>
    internal TSketch? Held(int group) => group < _groups ? _sketches[group] : null;

    /// <summary>Counts <paramref name="bytes"/> more that the sketches hold.</summary>
    private protected void Grew(long bytes) => _bytes += bytes;

    /// <summary>The groups the slot holds.</summary>
    private protected int Groups => _groups;

    internal override void Govern(TableArrays account) => _account = account;

    internal override void EnsureGroups(int groups)
    {
        if (groups > _sketches.Length)
        {
            // References, which no block holds: the slot's own array, counted as a block would be.
            TableArrays.ResizeOwned(_account, ref _sketches, Scratch.Capacity(groups, _sketches.Length));
        }

        _groups = Math.Max(_groups, groups);
    }

    /// <summary>
    /// A row of states merges the sketch of the values it stands for, a table of sketches', into its group's, so that the
    /// group's sketch is the one its rows would have made: a distinct count's hashes or registers, a distribution's
    /// buckets on a grid as fine as the slot's or finer.
    /// </summary>
    internal override bool StepStates(in StateInput input, ReadOnlySpan<ulong> selection, ReadOnlySpan<int> groups)
    {
        if (input.SketchViews.IsEmpty && groups.Length > 0)
        {
            return false;
        }

        long grown = 0;
        if (selection.IsEmpty)
        {
            for (int row = 0; row < groups.Length; row++)
            {
                grown += Merge(groups[row], input.Sketch(row));
            }
        }
        else
        {
            RowCursor cursor = new RowCursor(selection, 0, groups.Length);
            while (cursor.Next(out int row))
            {
                grown += Merge(groups[row], input.Sketch(row));
            }
        }

        _bytes += grown;
        Stepped(grown, groups.Length);
        return true;
    }

    /// <summary>Each group's sketch as a table of sketches holds it; an empty one for a group of no value, which merges nothing.</summary>
    internal override void ExportStates(ReadOnlySpan<int> groups, in StateExport into)
    {
        ArrayBufferWriter<byte> written = new ArrayBufferWriter<byte>();
        for (int i = 0; i < groups.Length; i++)
        {
            written.ResetWrittenCount();
            (Held(groups[i]) ?? New()).Encode(written);
            into.Sketches[i] = written.WrittenSpan.ToArray();
        }
    }

    /// <summary>Merges an encoded sketch into a group's: what it grew by.</summary>
    private long Merge(int group, ReadOnlySpan<byte> encoded)
    {
        TSketch sketch = Sketch(group);
        long before = sketch.Bytes;
        sketch.MergeEncoded(encoded);
        return sketch.Bytes - before;
    }

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        TSketch?[] theirs = ((SketchSlot<TSketch, TResult>)other)._sketches;
        for (int i = 0; i < from.Length; i++)
        {
            if (theirs[from[i]] is { } sketch)
            {
                TSketch mine = Sketch(into[i]);
                long before = mine.Bytes;
                mine.Merge(sketch);
                _bytes += mine.Bytes - before;
            }
        }
    }

    /// <summary>
    /// A group new to this table takes the other's sketch as it is, where the slot can hold it (<see cref="Adopts"/>), and
    /// the other forgets it; the others merge. A part of a merge at 32 lanes made each group's sketch anew and merged the
    /// lane's into it: a quantile per service and hour over a week (T6) made 100 800 sketches and their arrays an ask
    /// beside the lanes' own.
    /// </summary>
    internal override void MoveFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        TSketch?[] theirs = ((SketchSlot<TSketch, TResult>)other)._sketches;
        for (int i = 0; i < from.Length; i++)
        {
            if (theirs[from[i]] is not { } sketch)
            {
                continue;
            }

            if (_sketches[into[i]] is null && Adopts(sketch))
            {
                _sketches[into[i]] = sketch;
                theirs[from[i]] = null;
                _bytes += sketch.Bytes;
                continue;
            }

            TSketch mine = Sketch(into[i]);
            long before = mine.Bytes;
            mine.Merge(sketch);
            _bytes += mine.Bytes - before;
        }
    }

    /// <summary>
    /// Whether the slot takes <paramref name="sketch"/>, another table's, as its own: its arrays given back where its own
    /// sketches give theirs. None by default.
    /// </summary>
    private protected virtual bool Adopts(TSketch sketch) => false;

    internal override void Keep(ReadOnlySpan<int> groups)
    {
        // In place, the groups ascending: a kept sketch moves down to its place, which its own group's or one before it
        // emptied already, and one left is let go. No array aside: a sketch is a reference, which no block holds.
        long bytes = 0;
        int next = 0;
        for (int group = 0; group < _groups; group++)
        {
            TSketch? sketch = _sketches[group];
            _sketches[group] = null;
            if (next < groups.Length && groups[next] == group)
            {
                _sketches[next++] = sketch;
                bytes += sketch?.Bytes ?? 0;
            }
            else if (sketch is not null)
            {
                Released(sketch);
            }
        }

        _groups = groups.Length;
        _bytes = bytes;
    }

    internal override void Release()
    {
        if (_sketches.Length > 0)
        {
            for (int group = 0; group < _groups; group++)
            {
                if (_sketches[group] is { } sketch)
                {
                    Released(sketch);
                }
            }

            _account.Disown(_sketches);
            _sketches = [];
        }

        _groups = 0;
        _bytes = 0;
    }

    internal override long Footprint => ((long)_sketches.Length * IntPtr.Size) + _bytes;

    internal override long GrowthFor(int more) =>
        (_groups + (long)more > _sketches.Length ? (long)Scratch.Capacity(_groups + more, _sketches.Length) * IntPtr.Size : 0)
        + (more * ValueBytes);

    /// <summary>Merging another lane's sketches grows those of the groups both hold too: by what the other's hold at most.</summary>
    internal override long GrowthFor(AggregateSlot from, int groups) => GrowthFor(groups) + ((SketchSlot<TSketch, TResult>)from)._bytes;

    internal override bool SpillsStates => true;

    internal override bool HoldsSketches => true;

    internal override void WriteStates(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        // One delegate for the groups written, where each sketch was handed a new one: 64 bytes a group spilled.
        Action<long> write = buffer.Write;
        foreach (int group in groups)
        {
            if (_sketches[group] is { } sketch)
            {
                buffer.Write(1);
                sketch.Write(write);
            }
            else
            {
                buffer.Write(0);
            }
        }
    }

    internal override void ReadStates(ref SpillReader reader, int count)
    {
        EnsureGroups(count);
        for (int group = 0; group < count; group++)
        {
            if (reader.Read<int>() == 0)
            {
                continue;
            }

            TSketch sketch = Read(ref reader);
            _sketches[group] = sketch;
            _bytes += sketch.Bytes;
        }
    }
}
