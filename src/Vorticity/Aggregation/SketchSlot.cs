using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Buffers;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>A sketch a slot keeps a group's values in: what it holds, its merges, and the words a spill keeps of it.</summary>
/// <typeparam name="TSelf">The sketch.</typeparam>
internal interface IGroupSketch<TSelf>
    where TSelf : class, IGroupSketch<TSelf>
{
    /// <summary>The bytes of the sketch itself, its arrays apart.</summary>
    static abstract int ObjectBytes { get; }

    /// <summary>The bytes the sketch's arrays hold.</summary>
    long Bytes { get; }

    /// <summary>The bytes of the arrays no account counts that it held when it was last asked (<see cref="Untold"/>).</summary>
    long Told { get; }

    /// <summary>The bytes of the arrays no account counts that it holds more, or less, than <see cref="Told"/>, which counts them from now on.</summary>
    long Untold();

    /// <summary>Whether the sketch has met no value.</summary>
    bool IsEmpty { get; }

    /// <summary>
    /// Merges <paramref name="other"/> into this sketch, which takes what it holds: refused room halfway, the values are in one
    /// or the other, and the same merge again goes on from there.
    /// </summary>
    void Drain(TSelf other);

    /// <summary>Merges <paramref name="other"/> into this sketch, and leaves it as it is: refused room halfway, this one holds part of it, and is let go of.</summary>
    void Merge(TSelf other);

    /// <summary>Merges a sketch in the form a table of sketches keeps it into this one.</summary>
    void MergeEncoded(ReadOnlySpan<byte> bytes);

    /// <summary>Forgets every value.</summary>
    void Clear();

    /// <summary>Writes the sketch as words, which a spill reads back.</summary>
    void Write(Action<long> word);

    /// <summary>Writes the sketch in the form a table of sketches keeps it, which <see cref="MergeEncoded"/> reads.</summary>
    void Encode(IBufferWriter<byte> into);
}

/// <summary>
/// An aggregate whose state is a sketch per group: a group's first values are kept in line, then, for a slot that keeps more
/// of them, in cells (<see cref="ValueCells{T}"/>), both in blocks the query's memory counts, and its sketch is made once it
/// holds more. The sketches are counted as they grow, merged from a table of sketches' rows and from other lanes, kept and
/// released with their groups, and written to pages as their words.
/// </summary>
/// <remarks>
/// <para>
/// A value counts once: what the slot was refused room for in the middle of a batch, or of a merge, goes on where it stopped
/// (<see cref="AggregateSlot.Folded"/>), to the value.
/// </para>
/// <para>
/// A million groups of a few values each made a sketch and its arrays each, reached through an array of a million references:
/// three cache misses in a chain a row, and a million objects aged to the oldest generation, 645 ms and 146 MB a question
/// for a distinct count. Eight questions of a quantile over 1.6 million groups spent their time collecting them. A distinct
/// count's groups of 5 to 64 values each had one still: 32 questions over 270 thousand groups stopped 62 % of their time.
/// </para>
/// </remarks>
/// <typeparam name="TSketch">The sketch.</typeparam>
/// <typeparam name="TFirst">What the slot keeps of a value in line: its hash, its bucket.</typeparam>
/// <typeparam name="TResult">The answer.</typeparam>
internal abstract class SketchSlot<TSketch, TFirst, TResult> : AggregateSlot<TResult>
    where TSketch : class, IGroupSketch<TSketch>
    where TFirst : unmanaged
{
    /// <summary>What <see cref="Counts"/> says of a group whose sketch holds its values.</summary>
    private protected const byte InSketch = byte.MaxValue;

    // The first values each group may keep in line, and those it may keep before its sketch is made: in a cell past the
    // first, whose number lies at the group's place in line.
    private readonly int _most;
    private readonly int _limit;
    private Block<TFirst> _firsts;
    private Block<byte> _counts;
    private ValueCells<TFirst>? _cells;

    // The sketches of the groups past their first values; empty until one is.
    private TSketch?[] _sketches = [];
    private int _groups;

    // What the sketches hold, themselves and their arrays; of it, what no account counts as it is taken, the sketches and
    // the arrays of their own; and what the slot's account was told of that.
    private long _bytes;
    private long _small;
    private long _told;
    private TableArrays _account = TableArrays.Uncounted;

    /// <summary>What the states take their memory from.</summary>
    private protected TableArrays Account => _account;

    // Of the group a merge is at, the first values already added; and the sketch of a row of states, decoded and not merged
    // whole yet.
    private int _added;
    private TSketch? _halfway;

    // The one the last row was decoded in, empty, for the next.
    private TSketch? _spare;

    /// <param name="most">The first values a group keeps in line.</param>
    /// <param name="limit">The values it keeps before its sketch is made: as many, or up to a cell's (<see cref="ValueCells{T}.Most"/>).</param>
    private protected SketchSlot(int most, int limit) => (_most, _limit) = (most, limit);

    /// <summary>A sketch of no value.</summary>
    private protected abstract TSketch New();

    /// <summary>A sketch a spill keeps as the words <see cref="IGroupSketch{TSelf}.Write"/> wrote, read back.</summary>
    private protected abstract TSketch Read(ref SpillReader reader);

    /// <summary>Adds the first values a group kept to its sketch, made for them.</summary>
    private protected abstract void AddFirsts(TSketch sketch, ReadOnlySpan<TFirst> firsts);

    /// <summary>Adds one value another table kept out of a sketch to <paramref name="group"/>.</summary>
    private protected abstract void AddFirst(int group, TFirst first);

    /// <summary>
    /// Writes a group's first values as the sketch of them writes itself (<see cref="IGroupSketch{TSelf}.Encode"/>), through
    /// <paramref name="scratch"/>, a sketch made for the first group and used again for the next, when it takes one.
    /// </summary>
    private protected abstract void EncodeFirsts(ReadOnlySpan<TFirst> firsts, ref TSketch? scratch, IBufferWriter<byte> into);

    /// <summary>A sketch the slot lets go of, its group released or left out: one that took its arrays from the slot's account gives them back here.</summary>
    private protected virtual void Released(TSketch sketch)
    {
    }

    /// <summary>The values each group keeps out of a sketch, or <see cref="InSketch"/>: read by the loops that fold rows, until the groups grow.</summary>
    private protected Span<byte> Counts => _counts.AsSpan();

    /// <summary>The values in line, as many places a group as the slot keeps: read by the loops that fold rows, until the groups grow.</summary>
    private protected Span<TFirst> Firsts => _firsts.AsSpan();

    /// <summary>The first values <paramref name="group"/> keeps, in line or in its cell; none for one whose sketch holds them.</summary>
    private protected ReadOnlySpan<TFirst> FirstsOf(int group)
    {
        if (group >= _counts.Length || _counts[group] is not (var held and < InSketch))
        {
            return default;
        }

        return held <= _most ? _firsts.AsSpan(group * _most, held) : _cells!.Of(CellOf(group), held);
    }

    /// <summary>
    /// Keeps <paramref name="value"/> after a group's first ones, in line while they are few, then in its cell, a longer one
    /// taken as they fill it; false, and nothing kept, once the group holds as many as it may, or a sketch.
    /// </summary>
    private protected bool TryKeep(int group, TFirst value)
    {
        int held = _counts[group];
        if (held >= _limit)
        {
            return false;
        }

        if (held < _most)
        {
            _firsts[(group * _most) + held] = value;
        }
        else
        {
            if (held == _most || held == ValueCells<TFirst>.LengthFor(held))
            {
                Lengthen(group, held);
            }

            _cells!.Of(CellOf(group), held + 1)[held] = value;
        }

        _counts[group] = (byte)(held + 1);
        return true;
    }

    /// <summary>A group's <paramref name="held"/> values moved from its line, or its full cell, to a cell that holds one more.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Lengthen(int group, int held)
    {
        _cells ??= new ValueCells<TFirst>();
        int cell = _cells.Take(_account, ValueCells<TFirst>.LengthFor(held + 1));
        FirstsOf(group).CopyTo(_cells.Of(cell, held));
        LetCell(group);
        CellOf(group) = cell;
    }

    /// <summary>The number of a group's cell, at its place in line: that of a group that holds more values than fit there.</summary>
    private ref int CellOf(int group) => ref Unsafe.As<TFirst, int>(ref _firsts[group * _most]);

    /// <summary>The cell of a group that has one left to the next group.</summary>
    private void LetCell(int group)
    {
        if (_counts[group] is var held and < InSketch && held > _most)
        {
            _cells!.Free(CellOf(group), ValueCells<TFirst>.LengthFor(held));
        }
    }

    /// <summary>A group's sketch, made of the first values it kept when it has none.</summary>
    internal TSketch Sketch(int group) => _counts[group] == InSketch ? _sketches[group]! : Sketched(group);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private TSketch Sketched(int group)
    {
        // Its own bytes first, and those the others grew by since: refused, the group keeps its first values.
        _account.Weigh(ref _told, _small + TSketch.ObjectBytes);
        TSketch sketch = New();
        Hold(group, sketch);
        return sketch;
    }

    /// <summary>Room for the reference to the sketch of <paramref name="group"/>.</summary>
    private void FitSketch(int group)
    {
        if (group >= _sketches.Length)
        {
            // References, which no block holds: the slot's own array, counted as a block would be. As far as this group: those of
            // many values come among the first, and a reference for each of the others was most of what the array took.
            int length = (int)Math.Min(_counts.Length, Math.Max(2L * _sketches.Length, BitOperations.RoundUpToPowerOf2((uint)group + 1)));
            TableArrays.ResizeOwned(_account, ref _sketches, length);
        }
    }

    /// <summary>
    /// Makes <paramref name="sketch"/> the group's, what it holds already counted with it, and the first values the group kept
    /// added to it.
    /// </summary>
    private void Hold(int group, TSketch sketch)
    {
        FitSketch(group);
        AddFirsts(sketch, FirstsOf(group));
        LetCell(group);
        _sketches[group] = sketch;
        _counts[group] = InSketch;
        _bytes += TSketch.ObjectBytes;
        _small += TSketch.ObjectBytes + sketch.Told;
        Grew(sketch, sketch.Bytes);
    }

    /// <summary>A group's sketch; null for one that keeps its values itself, or holds none.</summary>
    internal TSketch? Held(int group) => group < _sketches.Length ? _sketches[group] : null;

    /// <summary>
    /// Counts what a sketch grew by, <paramref name="bytes"/> of its arrays. The slot's account is told of those it does not
    /// count by itself later (<see cref="Weigh"/>): never in the middle of a value.
    /// </summary>
    private protected void Grew(TSketch sketch, long bytes)
    {
        _bytes += bytes;
        _small += sketch.Untold();
    }

    /// <summary>Tells the account what the sketches hold that it does not count by itself: between two values.</summary>
    /// <exception cref="NoRoomException">There is no room for it.</exception>
    private protected void Weigh() => _account.Weigh(ref _told, _small);

    internal override bool Grows => true;

    internal override void GoOn(AggregateSlot gone)
    {
        base.GoOn(gone);
        SketchSlot<TSketch, TFirst, TResult> before = (SketchSlot<TSketch, TFirst, TResult>)gone;
        (_added, _halfway) = (before._added, before._halfway);
        before._halfway = null;
    }

    /// <summary>The groups the slot holds.</summary>
    private protected int Groups => _groups;

    internal override void Govern(TableArrays account) => _account = account;

    internal override void EnsureGroups(int groups)
    {
        // Each against its own length: refused between the two, the second is still to grow.
        if (groups > _counts.Length)
        {
            TableArrays.Resize(_account, ref _counts, Capacity(groups));
        }

        if (_counts.Length * _most > _firsts.Length)
        {
            TableArrays.Resize(_account, ref _firsts, _counts.Length * _most);
        }

        _groups = Math.Max(_groups, groups);
    }

    /// <summary>The groups the arrays make room for once they hold <paramref name="groups"/>: twice those they did, or as many.</summary>
    private int Capacity(long groups) => (int)Math.Max(groups, Math.Min(2L * _counts.Length, int.MaxValue / _most));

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

        RowCursor cursor = new RowCursor(selection, Folded, groups.Length);
        int row = Folded;
        try
        {
            while (cursor.Next(out row))
            {
                Weigh();
                Merge(groups[row], input.Sketch(row));
            }
        }
        catch (NoRoomException)
        {
            Folded = row;
            throw;
        }

        return true;
    }

    /// <summary>Adds the values of an encoded sketch to <paramref name="group"/>, one at a time; false, and nothing added, where it is not made of them.</summary>
    private protected virtual bool TryAddEncoded(int group, ReadOnlySpan<byte> encoded) => false;

    /// <summary>Merges a sketch in its encoded form into a group's: into an empty one as it comes, decoded first for another.</summary>
    private void Merge(int group, ReadOnlySpan<byte> encoded)
    {
        if (_counts[group] != InSketch && TryAddEncoded(group, encoded))
        {
            return;
        }

        TSketch sketch = Sketch(group);
        long before = sketch.Bytes;
        try
        {
            if (sketch.IsEmpty && _halfway is null)
            {
                Load(sketch, encoded);
            }
            else
            {
                if (_halfway is null)
                {
                    TSketch decoded = _spare ?? Apart();
                    _spare = null;
                    Load(decoded, encoded);
                    _halfway = decoded;
                }

                sketch.Drain(_halfway);
                _halfway.Clear();
                (_spare, _halfway) = (_halfway, null);
            }
        }
        finally
        {
            Grew(sketch, sketch.Bytes - before);
        }
    }

    /// <summary>Loads an empty sketch, whole or not at all.</summary>
    private static void Load(TSketch sketch, ReadOnlySpan<byte> encoded)
    {
        bool loaded = false;
        try
        {
            sketch.MergeEncoded(encoded);
            loaded = true;
        }
        finally
        {
            if (!loaded)
            {
                sketch.Clear();
            }
        }
    }

    /// <summary>An empty sketch of the slot's own, outside its account: what a row of states is decoded in for the moment it takes to merge it.</summary>
    private protected abstract TSketch Apart();

    /// <summary>Gives back what a sketch of <see cref="Apart"/>'s holds.</summary>
    private protected virtual void LetApartGo(TSketch sketch)
    {
    }

    /// <summary>
    /// Each group's sketch as a table of sketches holds it, a group that keeps its values itself, or none, written as the
    /// sketch of them would be, the same bytes.
    /// </summary>
    internal override void ExportStates(ReadOnlySpan<int> groups, in StateExport into)
    {
        ArrayBufferWriter<byte> written = new ArrayBufferWriter<byte>();
        TSketch? scratch = null;
        for (int i = 0; i < groups.Length; i++)
        {
            written.ResetWrittenCount();
            if (Held(groups[i]) is { } sketch)
            {
                sketch.Encode(written);
            }
            else
            {
                EncodeFirsts(FirstsOf(groups[i]), ref scratch, written);
            }

            into.Sketches[i] = written.WrittenSpan.ToArray();
        }
    }

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        SketchSlot<TSketch, TFirst, TResult> theirs = (SketchSlot<TSketch, TFirst, TResult>)other;
        int at = 0;
        try
        {
            for (; at < from.Length; at++)
            {
                Weigh();
                MergeOne(theirs, from[at], into[at]);
            }
        }
        catch (NoRoomException)
        {
            // Those before are merged: the next merge begins past them.
            Folded += at;
            throw;
        }
    }

    /// <summary>Another table's group merged into one of this: its first values added, or its sketch merged.</summary>
    private void MergeOne(SketchSlot<TSketch, TFirst, TResult> theirs, int from, int into)
    {
        if (theirs.Held(from) is not { } sketch)
        {
            ReadOnlySpan<TFirst> firsts = theirs.FirstsOf(from);
            if (_counts[into] == 0 && _added == 0)
            {
                Copy(into, firsts);
                return;
            }

            for (; _added < firsts.Length; _added++)
            {
                AddFirst(into, firsts[_added]);
            }

            _added = 0;
            return;
        }

        TSketch mine = Sketch(into);
        long before = mine.Bytes;
        try
        {
            if (LeavesOther)
            {
                mine.Merge(sketch);
            }
            else
            {
                mine.Drain(sketch);
            }
        }
        finally
        {
            Grew(mine, mine.Bytes - before);
        }
    }

    /// <summary>The first values of a group that holds none: <paramref name="firsts"/>, another table's or read back.</summary>
    private void Copy(int group, ReadOnlySpan<TFirst> firsts) => firsts.CopyTo(Room(group, firsts.Length));

    /// <summary>The place of the first values of a group that holds none, <paramref name="values"/> of them, counted as held: the caller writes them.</summary>
    private Span<TFirst> Room(int group, int values)
    {
        Span<TFirst> room;
        if (values <= _most)
        {
            room = _firsts.AsSpan(group * _most, values);
        }
        else
        {
            _cells ??= new ValueCells<TFirst>();
            int cell = _cells.Take(_account, ValueCells<TFirst>.LengthFor(values));
            CellOf(group) = cell;
            room = _cells.Of(cell, values);
        }

        _counts[group] = (byte)values;
        return room;
    }

    internal override void Keep(ReadOnlySpan<int> groups)
    {
        // In place, the groups ascending: a kept group's values move down to its place, which its own group's or one before
        // it emptied already, and a sketch left is let go. No array aside: a sketch is a reference, which no block holds.
        long bytes = 0;
        long small = 0;
        int next = 0;
        for (int group = 0; group < _groups; group++)
        {
            bool kept = next < groups.Length && groups[next] == group;
            if (group < _sketches.Length && _sketches[group] is { } sketch)
            {
                _sketches[group] = null;
                if (kept)
                {
                    _sketches[next] = sketch;
                    bytes += sketch.Bytes + TSketch.ObjectBytes;
                    small += sketch.Told + TSketch.ObjectBytes;
                }
                else
                {
                    Released(sketch);
                }
            }

            if (kept)
            {
                if (next != group)
                {
                    _firsts.AsSpan(group * _most, _most).CopyTo(_firsts.AsSpan(next * _most));
                    _counts[next] = _counts[group];
                }

                next++;
            }
            else
            {
                LetCell(group);
            }
        }

        _counts.AsSpan(groups.Length, _groups - groups.Length).Clear();
        _groups = groups.Length;
        _bytes = bytes;
        _small = small;
        _account.Weigh(ref _told, _small);
    }

    internal override void Release()
    {
        if ((_spare ?? _halfway) is { } apart)
        {
            LetApartGo(apart);
            (_spare, _halfway) = (null, null);
        }

        if (_sketches.Length > 0)
        {
            foreach (TSketch? sketch in _sketches.AsSpan(0, Math.Min(_groups, _sketches.Length)))
            {
                if (sketch is not null)
                {
                    Released(sketch);
                }
            }

            _account.Disown(_sketches);
            _sketches = [];
        }

        if (_counts.Length > 0)
        {
            _account.Return(_counts);
            _account.Return(_firsts);
            (_counts, _firsts) = (default, default);
        }

        _cells?.Release(_account);

        _groups = 0;
        _bytes = 0;
        _small = 0;
        _account.Weigh(ref _told, 0);
    }

    internal override long Footprint =>
        ((long)_sketches.Length * IntPtr.Size) + ((long)_firsts.Length * Unsafe.SizeOf<TFirst>()) + _counts.Length + CellBytes + _bytes;

    private long CellBytes => _cells?.Bytes ?? 0;

    internal override bool SpillsStates => true;

    // What a spill writes ahead of a group's state: nothing after it, its sketch's words, or its first values, as many as it says past this.
    private const int NoState = 0;
    private const int SketchState = 1;

    /// <summary>
    /// Each group's state: its sketch's words, or the values it keeps itself, as they lie. No sketch is made for them, here
    /// nor as they are read back: a spill is where memory runs short.
    /// </summary>
    internal override void WriteStates(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        // One delegate for the groups written, where each sketch was handed a new one: 64 bytes a group spilled.
        Action<long>? write = null;
        foreach (int group in groups)
        {
            if (Held(group) is { } sketch)
            {
                buffer.Write(SketchState);
                sketch.Write(write ??= buffer.Write);
                continue;
            }

            ReadOnlySpan<byte> firsts = MemoryMarshal.AsBytes(FirstsOf(group));
            buffer.Write(firsts.IsEmpty ? NoState : SketchState + (firsts.Length / Unsafe.SizeOf<TFirst>()));
            firsts.CopyTo(buffer.Take(firsts.Length));
        }
    }

    internal override void ReadStates(ref SpillReader reader, int count)
    {
        EnsureGroups(count);
        for (int group = 0; group < count; group++)
        {
            int state = reader.Read<int>();
            if (state == SketchState)
            {
                FitSketch(group);
                Hold(group, Read(ref reader));
            }
            else if (state != NoState)
            {
                reader.Read(Room(group, state - SketchState));
            }
        }
    }
}
