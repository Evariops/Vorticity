using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>What the statistics say of each column of a key: whether it is sorted, and what bounds an integer.</summary>
/// <param name="Sorted">Whether each column is sorted, in the key's order.</param>
/// <param name="Bounds">The values each integer column holds, when the statistics hold them exactly.</param>
/// <param name="Rows">The rows of the source, which bound what a table of groups by value may span; -1 when unknown.</param>
internal readonly record struct KeyFacts(bool[] Sorted, KeyBounds?[] Bounds, long Rows = -1);

/// <summary>
/// A key of two to eight columns as the numbers its parts have in indexes of their own, packed into
/// one word: each column is grouped by the index of a key of one column, with that index's paths by
/// run, by code and by value, its nulls in its null group, and the tuple of the parts' groups is the
/// key. No row is encoded into bytes; a row whose parts are the row before's is a comparison of
/// words.
/// </summary>
/// <remarks>
/// <para>
/// When every part hands its rows as ranges, constant, run-end or sorted, the key's ranges are the
/// parts' cut at the union of their boundaries, one lookup a range.
/// </para>
/// <para>
/// The parts' numbers are dense, from 0 in the order their values are met: while the product of
/// their counts, each rounded up to a power of two, stays under 2^16, a table indexed by the
/// numbers side by side holds the groups in front of the hash, and grows with the parts. Past that,
/// the hash alone.
/// </para>
/// <para>
/// Two numbers of 32 bits make a word of 64, multiplied by an odd number drawn once a process: the
/// product spreads the tuples of small numbers over the whole word, and is undone by the number's
/// inverse. The groups are found by open addressing, a slot from the top bits of the word, in a
/// table of group numbers at most half full; the words are kept once, by group. A word of 128 bits
/// is mixed by the same number before its top bits are read, one of 256 bits each of its four words in
/// turn. Drawn once a process, the number cannot be aimed at: no data is built to crowd the slots.
/// </para>
/// <para>
/// Five columns and more went through <see cref="CompositeKeys"/>, each row's values encoded into bytes,
/// hashed and stored, the merge hashing them again: db-benchmark's q10, six columns of which three are
/// texts and a group nearly a row, spent half its cycles there at fourteen lanes.
/// </para>
/// </remarks>
/// <typeparam name="TKey">The word: <see cref="ulong"/> for two parts, <see cref="UInt128"/> for three or four, <see cref="PackedTuple"/> for five to eight.</typeparam>
internal sealed class PackedKeys<TKey> : GroupKeys
    where TKey : unmanaged, IEquatable<TKey>
{
    /// <summary>The bits the table of groups is indexed by at most: 2^16 slots, a quarter of a megabyte.</summary>
    private const int TableBits = 16;

    /// <summary>An odd multiplier drawn once a process: its product spreads the bits of a tuple of small numbers.</summary>
    private static readonly ulong Odd = ((ulong)Random.Shared.NextInt64() << 1) | 1;

    /// <summary>The inverse of <see cref="Odd"/> modulo 2^64, which takes a product back to the pair.</summary>
    private static readonly ulong Inverse = Invert(Odd);

    private readonly ColumnShape[] _shapes;
    private readonly KeyFacts? _facts;
    private readonly GroupKeys[] _parts;
    private readonly ScratchBlock<int>[] _ids;
    private readonly GroupRanges[] _partRanges;
    private readonly bool[] _ranged;
    // The first blocks rented from the pool, which lanes and the parts of a merge make keys at every query from: allocated
    // anew, three small arrays a key made.
    private Block<TKey> _keys = Buffers.Blocks.Rent<TKey>(16);

    // The groups by open addressing, the slots a power of two at most half full: a slot's group plus one, zero
    // for none, below the bits of the hash under its home's, a word compared only where those agree, as RawKeys
    // finds its words. A tag and a group apart were two lines read a row past a cache.
    private Block<uint> _words = Buffers.Blocks.RentCleared<uint>(32);

    // The table of groups, -1 for a tuple not met yet, none once the parts outgrow it: each part's
    // number in its own bits, from bit _shifts[p], _bits[p] of them.
    private Block<int> _table;
    private readonly int[] _bits;
    private readonly int[] _shifts;
    private ScratchBlock<int> _slots;

    // Scratch kept from one call to the next: a part's numbers for an append, and for a keep the
    // numbers the kept groups hold and their new ones.
    private ScratchBlock<int> _partIds;
    private ScratchBlock<int> _renumbered;
    private ScratchBlock<int> _held;

    // For a spill, each part number's place among the distinct numbers a part writes, -1 for one not met: -1 throughout
    // between two writes.
    private ScratchBlock<int> _placeOf;

    // The lane's account its tables grow under, the query's memory's.
    private readonly TableArrays _account;

    // Whether the columns' indexes are its own, and whether they were lent to the parts of a merge or to the partitions
    // rebased on them: a release gives back only indexes of its own it never lent, which nothing else reads.
    private bool _ownsParts;
    private bool _lentParts;

    /// <param name="shapes">The key's columns.</param>
    /// <param name="facts">What the statistics say of them.</param>
    /// <param name="shared">The indexes of the columns, shared by the parts of a parallel merge; fresh ones when null.</param>
    /// <param name="account">The lane's account its tables and its columns' indexes grow from; null for tables nothing counts.</param>
    internal PackedKeys(ColumnShape[] shapes, KeyFacts? facts, GroupKeys[]? shared = null, TableArrays? account = null)
    {
        _shapes = shapes;
        _facts = facts;
        _account = account ?? TableArrays.Uncounted;
        _ownsParts = shared is null;
        _parts = new GroupKeys[shapes.Length];
        _ids = new ScratchBlock<int>[shapes.Length];
        _partRanges = new GroupRanges[shapes.Length];
        _ranged = new bool[shapes.Length];
        _bits = new int[shapes.Length];
        _shifts = new int[shapes.Length];
        for (int p = 0; p < shapes.Length; p++)
        {
            _parts[p] = shared?[p] ?? AggregationPlan.Single(shapes[p], facts?.Sorted[p] ?? false, facts?.Bounds[p], account: account);
            _partRanges[p] = new GroupRanges();
            _bits[p] = 2;
        }

        // A part of a merge is merged into, never assigned rows: no table of numbers.
        if (shared is null)
        {
            Rebuild();
        }
    }

    internal override bool Assign(CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, ReadOnlySpan<ulong> selection, Block<int> rowGroups, GroupRanges ranges)
    {
        bool ranged = true;
        for (int p = 0; p < _parts.Length; p++)
        {
            Scratch.Grow(ref _ids[p], rows);
            _partRanges[p].Clear();
            _ranged[p] = _parts[p].Assign(arena, nodes.Slice(p, 1), rows, selection, _ids[p], _partRanges[p]);
            ranged &= _ranged[p];
        }

        // The table covers every number the parts have handed out, before a slot is reckoned.
        Cover();
        if (ranged)
        {
            Cut(selection, ranges);
            return true;
        }

        for (int p = 0; p < _parts.Length; p++)
        {
            if (_ranged[p])
            {
                GroupRanges partRanges = _partRanges[p];
                Span<int> ids = _ids[p].AsSpan(0, rows);
                for (int r = 0; r < partRanges.Count; r++)
                {
                    ids[partRanges.StartAt(r)..partRanges.EndAt(r)].Fill(partRanges.GroupAt(r));
                }
            }
        }

        if (!_table.IsDefault)
        {
            TableRows(rows, selection, rowGroups);
        }
        else
        {
            HashedRows(rows, selection, rowGroups);
        }

        return false;
    }

    /// <summary>The parts of a key whose cursors <see cref="Cut"/> keeps on the stack, a quarter of a kibibyte each.</summary>
    private const int StackParts = 64;

    /// <summary>The parts' ranges cut at the union of their boundaries: a group a piece every part covers and the selection reaches.</summary>
    private void Cut(ReadOnlySpan<ulong> selection, GroupRanges ranges)
    {
        if (_parts.Length == 2)
        {
            CutPair(selection, ranges);
            return;
        }

        // On the stack for the keys of a few parts, a block of the pool past them: a key of the caller's, of any parts.
        using Scratch<int> atScratch = new(_parts.Length, stackalloc int[StackParts]);
        using Scratch<int> idScratch = new(_parts.Length, stackalloc int[StackParts]);
        Span<int> at = atScratch.Span;
        Span<int> ids = idScratch.Span;
        at.Clear();
        int lastGroup = -1;
        TKey last = default;
        while (true)
        {
            int start = 0;
            int end = int.MaxValue;
            for (int p = 0; p < _parts.Length; p++)
            {
                GroupRanges partRanges = _partRanges[p];
                if (at[p] >= partRanges.Count)
                {
                    return;
                }

                start = Math.Max(start, partRanges.StartAt(at[p]));
                end = Math.Min(end, partRanges.EndAt(at[p]));
            }

            if (start < end && RowMasks.Count(selection, start, end) > 0)
            {
                for (int p = 0; p < _parts.Length; p++)
                {
                    ids[p] = _partRanges[p].GroupAt(at[p]);
                }

                TKey key = Pack(ids);
                if (lastGroup < 0 || !key.Equals(last))
                {
                    last = key;
                    lastGroup = GroupOf(ids, key);
                }

                ranges.Add(start, end, lastGroup);
            }

            // Past the pieces that end first: every part whose range ends there steps to its next.
            for (int p = 0; p < _parts.Length; p++)
            {
                if (_partRanges[p].EndAt(at[p]) <= end)
                {
                    at[p]++;
                }
            }
        }
    }

    /// <summary><see cref="Cut"/> for two parts, their ranges read as spans.</summary>
    private void CutPair(ReadOnlySpan<ulong> selection, GroupRanges ranges)
    {
        ReadOnlySpan<int> firstStarts = _partRanges[0].Starts;
        ReadOnlySpan<int> firstEnds = _partRanges[0].Ends;
        ReadOnlySpan<int> firstGroups = _partRanges[0].Groups;
        ReadOnlySpan<int> secondStarts = _partRanges[1].Starts;
        ReadOnlySpan<int> secondEnds = _partRanges[1].Ends;
        ReadOnlySpan<int> secondGroups = _partRanges[1].Groups;
        Span<int> ids = stackalloc int[2];
        int a = 0;
        int b = 0;
        int lastFirst = -1;
        int lastSecond = -1;
        int lastGroup = -1;
        while (a < firstStarts.Length && b < secondStarts.Length)
        {
            int start = Math.Max(firstStarts[a], secondStarts[b]);
            int end = Math.Min(firstEnds[a], secondEnds[b]);
            if (start < end && (selection.IsEmpty || RowMasks.Count(selection, start, end) > 0))
            {
                if (firstGroups[a] != lastFirst || secondGroups[b] != lastSecond)
                {
                    lastFirst = firstGroups[a];
                    lastSecond = secondGroups[b];
                    ids[0] = lastFirst;
                    ids[1] = lastSecond;
                    lastGroup = GroupOf(ids, Pack(ids));
                }

                ranges.Add(start, end, lastGroup);
            }

            int firstEnd = firstEnds[a];
            int secondEnd = secondEnds[b];
            a += firstEnd <= end ? 1 : 0;
            b += secondEnd <= end ? 1 : 0;
        }
    }

    /// <summary>
    /// Each selected row's group by its tuple's word, a window of rows at a time: their words packed once, the groups at their
    /// home slots read together, and the rows left looked up in their order (<see cref="WordSlots"/>).
    /// </summary>
    [SkipLocalsInit]
    private void HashedRows(int rows, ReadOnlySpan<ulong> selection, Block<int> rowGroups)
    {
        Span<TKey> words = stackalloc TKey[WordSlots.Window];
        Span<int> left = stackalloc int[WordSlots.Window];
        using Scratch<int> idScratch = new(_parts.Length, stackalloc int[StackParts]);
        Span<int> ids = idScratch.Span;
        for (int start = 0; start < rows; start += WordSlots.Window)
        {
            int end = Math.Min(rows, start + WordSlots.Window);
            if (WordSlots.Sparse(selection, start, end))
            {
                RowCursor selected = new RowCursor(selection, start, end);
                while (selected.Next(out int row))
                {
                    for (int p = 0; p < ids.Length; p++)
                    {
                        ids[p] = _ids[p][row];
                    }

                    rowGroups[row] = Lookup(Pack(ids));
                }

                continue;
            }

            Span<TKey> window = words[..(end - start)];
            PackRows(start, window);
            Span<int> groups = rowGroups.AsSpan(start, window.Length);
            if (WordSlots.FindAtHome<TKey, WordHash>(_words, _keys, window, groups))
            {
                foreach (int i in left[..WordSlots.Left(groups, selection, start, left)])
                {
                    groups[i] = Lookup(window[i]);
                }
            }
        }
    }

    /// <summary>The words of the rows from <paramref name="start"/>, as <see cref="Pack"/> packs each: two parts a word of 64 bits, a pair of parts at a time.</summary>
    private void PackRows(int start, Span<TKey> words)
    {
        int stride = Unsafe.SizeOf<TKey>() / sizeof(ulong);
        Span<ulong> halves = MemoryMarshal.Cast<TKey, ulong>(words);
        for (int pair = 0; pair < stride; pair++)
        {
            int p = 2 * pair;
            if (p >= _parts.Length)
            {
                for (int i = 0; i < words.Length; i++)
                {
                    halves[(i * stride) + pair] = 0;
                }

                continue;
            }

            // The two numbers side by side; the word of two parts alone is mixed where it is packed.
            ReadOnlySpan<int> first = _ids[p].AsSpan(start, words.Length);
            ReadOnlySpan<int> second = p + 1 < _parts.Length ? _ids[p + 1].AsSpan(start, words.Length) : default;
            ulong odd = stride == 1 ? Odd : 1;
            ref ulong into = ref Unsafe.Add(ref MemoryMarshal.GetReference(halves), pair);
            if (second.IsEmpty)
            {
                for (int i = 0; i < first.Length; i++)
                {
                    Unsafe.Add(ref into, (nint)i * stride) = (uint)first[i];
                }
            }
            else
            {
                second = second[..first.Length];
                for (int i = 0; i < first.Length; i++)
                {
                    Unsafe.Add(ref into, (nint)i * stride) = ((uint)first[i] | ((ulong)(uint)second[i] << 32)) * odd;
                }
            }
        }
    }

    /// <summary>Each selected row's group read from the table, a tuple not met yet looked up in the hash once.</summary>
    private void TableRows(int rows, ReadOnlySpan<ulong> selection, Block<int> rowGroups)
    {
        // The slots a part at a time; a row the selection leaves out holds a number of no
        // consequence, never read below.
        Scratch.Grow(ref _slots, rows);
        Span<int> slots = _slots.AsSpan(0, rows);
        _ids[0].AsSpan(0, rows).CopyTo(slots);
        int mask = (1 << TableBits) - 1;
        for (int p = 1; p < _parts.Length; p++)
        {
            ReadOnlySpan<int> ids = _ids[p].AsSpan(0, rows);
            int shift = _shifts[p];
            int row = 0;
            if (Vector.IsHardwareAccelerated)
            {
                ref int slot = ref MemoryMarshal.GetReference(slots);
                ref int id = ref MemoryMarshal.GetReference(ids);
                Vector<int> masks = new Vector<int>(mask);
                for (; row <= rows - Vector<int>.Count; row += Vector<int>.Count)
                {
                    Vector<int> placed = Vector.LoadUnsafe(ref slot, (nuint)row) | Vector.ShiftLeft(Vector.LoadUnsafe(ref id, (nuint)row), shift);
                    (placed & masks).StoreUnsafe(ref slot, (nuint)row);
                }
            }

            for (; row < rows; row++)
            {
                slots[row] = (slots[row] | (ids[row] << shift)) & mask;
            }
        }

        Block<int> table = _table;
        using Scratch<int> tupleScratch = new(_parts.Length, stackalloc int[StackParts]);
        Span<int> tuple = tupleScratch.Span;
        int start = selection.IsEmpty && Avx2.IsSupported ? Gathered(table, slots, rowGroups, tuple) : 0;
        RowCursor cursor = new RowCursor(selection, start, rows);
        while (cursor.Next(out int row))
        {
            rowGroups[row] = GroupAt(table, slots[row], row, tuple);
        }
    }

    /// <summary>The group at a row's slot, the tuple looked up in the hash once when the table holds none yet.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GroupAt(Block<int> table, int slot, int row, Span<int> tuple)
    {
        int group = table[slot];
        if (group < 0)
        {
            for (int p = 0; p < _parts.Length; p++)
            {
                tuple[p] = _ids[p][row];
            }

            group = table[slot] = Lookup(Pack(tuple));
        }

        return group;
    }

    /// <summary>
    /// Every row's group gathered from the table at its slot, eight rows a step with AVX2, the rows all selected; a step
    /// one of whose slots holds no group yet goes a row at a time, the table learning each new tuple before the next row
    /// reads it.
    /// </summary>
    /// <returns>The rows taken, a multiple of eight.</returns>
    private unsafe int Gathered(Block<int> table, ReadOnlySpan<int> slots, Block<int> rowGroups, Span<int> tuple)
    {
        int rows = slots.Length;
        ref int slot = ref MemoryMarshal.GetReference(slots);
        ref int into = ref rowGroups.GetReference();
        Vector256<int> within = Vector256.Create(table.Length - 1);
        int row = 0;
        fixed (int* groups = table)
        {
            for (; row <= rows - 8; row += 8)
            {
                Vector256<int> found = Avx2.GatherVector256(groups, Vector256.LoadUnsafe(ref slot, (nuint)row) & within, 4);
                if (Vector256.LessThanAny(found, Vector256<int>.Zero))
                {
                    for (int r = row; r < row + 8; r++)
                    {
                        rowGroups[r] = GroupAt(table, slots[r], r, tuple);
                    }

                    continue;
                }

                found.StoreUnsafe(ref into, (nuint)row);
            }
        }

        return row;
    }

    /// <summary>The group of a tuple, through the table when there is one.</summary>
    private int GroupOf(ReadOnlySpan<int> ids, TKey key)
    {
        if (_table.IsDefault)
        {
            return Lookup(key);
        }

        Block<int> table = _table;
        int slot = Slot(ids);
        int group = table[slot];
        if (group < 0)
        {
            group = table[slot] = Lookup(key);
        }

        return group;
    }

    /// <summary>The table's slot of a tuple whose numbers the table covers.</summary>
    private int Slot(ReadOnlySpan<int> ids)
    {
        int slot = 0;
        for (int p = 0; p < ids.Length; p++)
        {
            slot |= ids[p] << _shifts[p];
        }

        return slot;
    }

    /// <summary>
    /// Widens the table to every number the parts have handed out, each part's bits rounded up to
    /// a power of two, or drops it for good once they need more than <see cref="TableBits"/>.
    /// </summary>
    private void Cover()
    {
        if (_table.IsDefault)
        {
            return;
        }

        bool grown = false;
        int total = 0;
        for (int p = 0; p < _parts.Length; p++)
        {
            int count = _parts[p].Count;
            while (count > 1 << _bits[p])
            {
                _bits[p]++;
                grown = true;
            }

            total += _bits[p];
        }

        if (total > TableBits)
        {
            DropTable();
            return;
        }

        if (grown)
        {
            Rebuild();
        }
    }

    /// <summary>The table of groups let go, its block given back: the parts outgrew it.</summary>
    private void DropTable()
    {
        _account.Return(_table);
        _table = default;
    }

    /// <summary>The table at the parts' bits, filled with every group's slot.</summary>
    private void Rebuild()
    {
        int shift = 0;
        for (int p = 0; p < _parts.Length; p++)
        {
            _shifts[p] = shift;
            shift += _bits[p];
        }

        if (shift > TableBits)
        {
            DropTable();
            return;
        }

        Block<int> table = !_table.IsDefault && _table.Length == 1 << shift ? _table : NewTable(1 << shift);
        table.Fill(-1);
        using Scratch<int> idScratch = new(_parts.Length, stackalloc int[StackParts]);
        Span<int> ids = idScratch.Span;
        for (int g = 0; g < Count; g++)
        {
            for (int p = 0; p < _parts.Length; p++)
            {
                ids[p] = Id(_keys[g], p);
            }

            table[SlotAt(ids, shift)] = g;
        }

        if (!table.SameBytes(_table))
        {
            DropTable();
        }

        _table = table;
    }

    /// <summary>A table of groups of <paramref name="length"/> slots, rented under the keys' account.</summary>
    private Block<int> NewTable(int length) => _account.Rent<int>(length, zeroed: false);

    private int SlotAt(ReadOnlySpan<int> ids, int bits)
    {
        int slot = Slot(ids);
        return slot & ((1 << bits) - 1);
    }

    /// <summary>The word of a tuple of the parts' numbers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TKey Pack(ReadOnlySpan<int> ids)
    {
        ulong low = (uint)ids[0] | ((ulong)(uint)ids[1] << 32);
        if (typeof(TKey) == typeof(ulong))
        {
            return Unsafe.BitCast<ulong, TKey>(low * Odd);
        }

        if (typeof(TKey) == typeof(PackedTuple))
        {
            return Unsafe.BitCast<PackedTuple, TKey>(new PackedTuple(low, PairAt(ids, 2), PairAt(ids, 4), PairAt(ids, 6)));
        }

        ulong high = (uint)ids[2] | (ids.Length > 3 ? (ulong)(uint)ids[3] << 32 : 0);
        return Unsafe.BitCast<UInt128, TKey>(new UInt128(high, low));
    }

    /// <summary>The numbers of parts <paramref name="first"/> and the next in one word, none past the parts.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PairAt(ReadOnlySpan<int> ids, int first) =>
        first >= ids.Length ? 0 : (uint)ids[first] | (first + 1 < ids.Length ? (ulong)(uint)ids[first + 1] << 32 : 0);

    /// <summary>The number part <paramref name="part"/> has in a word.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Id(TKey key, int part)
    {
        if (typeof(TKey) == typeof(ulong))
        {
            return (int)(uint)((Unsafe.BitCast<TKey, ulong>(key) * Inverse) >> (32 * part));
        }

        if (typeof(TKey) == typeof(PackedTuple))
        {
            return Unsafe.BitCast<TKey, PackedTuple>(key).Id(part);
        }

        return (int)(uint)(Unsafe.BitCast<TKey, UInt128>(key) >> (32 * part));
    }

    internal override GroupKeys Fresh() => new PackedKeys<TKey>(_shapes, _facts);

    /// <summary>
    /// The tuples' arrays back to the account they grew from, each column's index's to its own unless a merge's parts
    /// share them, and the scratch of the calls back to the pool; the keys are empty after. Left to the
    /// collector, every question grouped by a key of several columns grew them again: a count per service and per
    /// 12 hours from the synopsis tables of the time made 180 KB of arrays a question.
    /// </summary>
    internal override void Release()
    {
        if (_ownsParts && !_lentParts)
        {
            foreach (GroupKeys part in _parts)
            {
                part.Release();
            }
        }

        _account.Return(_keys);
        _account.Return(_words);
        _account.Return(_table);
        _keys = default;
        _words = default;
        _table = default;
        for (int p = 0; p < _ids.Length; p++)
        {
            Scratch.Return(ref _ids[p]);
            _partRanges[p].Release();
        }

        Scratch.Return(ref _slots);
        Scratch.Return(ref _partIds);
        Scratch.Return(ref _renumbered);
        Scratch.Return(ref _held);
        Scratch.Return(ref _placeOf);
        Count = 0;
    }

    /// <summary>The parts' indexes, the packed keys of the groups, the slots or the table that find them, and the scratch a keep reuses.</summary>
    internal override long Footprint
    {
        get
        {
            long bytes = ((long)_keys.Length * Unsafe.SizeOf<TKey>())
                + ((long)(_words.Length + _table.Length + _slots.Length + _partIds.Length + _renumbered.Length + _held.Length + _placeOf.Length) * sizeof(int));
            foreach (GroupKeys part in _parts)
            {
                bytes += part.Footprint;
            }

            return bytes;
        }
    }

    internal override void Keep(ReadOnlySpan<int> groups) => Keep(groups, carry: false);

    internal override void Carry(ReadOnlySpan<int> groups) => Keep(groups, carry: true);

    private void Keep(ReadOnlySpan<int> groups, bool carry)
    {
        // Each part keeps the numbers the kept groups hold, numbered again in their order, so that
        // no part holds more values than the open groups do; the words are packed again from them.
        using Scratch<int> idScratch = new(_parts.Length, stackalloc int[StackParts]);
        Span<int> ids = idScratch.Span;
        for (int p = 0; p < _parts.Length; p++)
        {
            int count = _parts[p].Count;
            Scratch.Grow(ref _renumbered, count);
            Span<int> renumbered = _renumbered.AsSpan(0, count);
            renumbered.Fill(-1);
            foreach (int group in groups)
            {
                renumbered[Id(_keys[group], p)] = 0;
            }

            Scratch.Grow(ref _held, count);
            int held = 0;
            for (int id = 0; id < count; id++)
            {
                if (renumbered[id] == 0)
                {
                    renumbered[id] = held;
                    _held[held++] = id;
                }
            }

            if (carry)
            {
                _parts[p].Carry(_held.AsSpan(0, held));
            }
            else
            {
                _parts[p].Keep(_held.AsSpan(0, held));
            }

            // The part's new numbers go into the words now: the next part reads its own from them.
            for (int i = 0; i < groups.Length; i++)
            {
                TKey key = _keys[groups[i]];
                for (int q = 0; q < _parts.Length; q++)
                {
                    ids[q] = q == p ? renumbered[Id(key, q)] : Id(key, q);
                }

                _keys[groups[i]] = Pack(ids);
            }
        }

        for (int i = 0; i < groups.Length; i++)
        {
            _keys[i] = _keys[groups[i]];
        }

        Count = groups.Length;
        Rehash(_words.Length);
        if (!_table.IsDefault)
        {
            Rebuild();
        }
    }

    internal override void MergeInto(GroupKeys target, ReadOnlySpan<int> groups, Span<int> map)
    {
        PackedKeys<TKey> into = (PackedKeys<TKey>)target;
        if (ReferenceEquals(into._parts[0], _parts[0]))
        {
            // Both read the same indexes of the columns, rebased for a merge in parts: the words are
            // the same.
            for (int i = 0; i < groups.Length; i++)
            {
                map[i] = into.Lookup(_keys[groups[i]]);
            }

            MergeSeen(target);
            return;
        }

        // The parts' numbers here become their numbers in the target's parts, then each tuple its
        // group there. The target's table learns them as its rows meet them: a tuple new to it had
        // no slot, and its next batch covers its parts' new numbers first. The parts' maps lie in one
        // block rented for the merge, where every lane's merge made one a part, a tenth of what a
        // question answered at sixteen lanes allocated.
        using Scratch<int> startScratch = new(_parts.Length + 1, stackalloc int[StackParts + 1]);
        Span<int> starts = startScratch.Span;
        for (int p = 0; p < _parts.Length; p++)
        {
            starts[p + 1] = starts[p] + _parts[p].Count;
        }

        Block<int> partMaps = Buffers.Blocks.Rent<int>(Math.Max(starts[^1], 1));
        try
        {
            for (int p = 0; p < _parts.Length; p++)
            {
                MergePartInto(into, p, groups, partMaps.AsSpan(starts[p], _parts[p].Count));
            }

            using Scratch<int> idScratch = new(_parts.Length, stackalloc int[StackParts]);
            Span<int> ids = idScratch.Span;
            for (int i = 0; i < groups.Length; i++)
            {
                TKey key = _keys[groups[i]];
                for (int p = 0; p < _parts.Length; p++)
                {
                    ids[p] = partMaps[starts[p] + Id(key, p)];
                }

                map[i] = into.Lookup(Pack(ids));
            }
        }
        finally
        {
            Buffers.Blocks.Return(partMaps);
        }

        MergeSeen(target);
    }

    /// <summary>
    /// The numbers of column <paramref name="p"/>'s values in <paramref name="into"/>, by their numbers here: every value's
    /// when every group is merged, those of <paramref name="groups"/> alone otherwise, a part of a table the target has no
    /// room for the rest of.
    /// </summary>
    private void MergePartInto(PackedKeys<TKey> into, int p, ReadOnlySpan<int> groups, Span<int> map)
    {
        if (groups.Length == Count)
        {
            _parts[p].MergeInto(into._parts[p], map);
            return;
        }

        Block<int> met = Buffers.Blocks.Rent<int>(Math.Max(2 * map.Length, 1));
        try
        {
            map.Fill(-1);
            int count = 0;
            foreach (int group in groups)
            {
                int id = Id(_keys[group], p);
                if (map[id] < 0)
                {
                    map[id] = count;
                    met[count++] = id;
                }
            }

            Span<int> numbers = met.AsSpan(map.Length, count);
            _parts[p].MergeInto(into._parts[p], met.AsSpan(0, count), numbers);
            for (int i = 0; i < count; i++)
            {
                map[met[i]] = numbers[i];
            }
        }
        finally
        {
            Buffers.Blocks.Return(met);
        }
    }

    /// <summary>By the word's hash, once the partitions are rebased on shared indexes of the columns: the same tuple, the same word everywhere.</summary>
    internal override void Parts(ulong seed, int shift, Span<byte> parts)
    {
        for (int g = 0; g < Count; g++)
        {
            (ulong low, ulong high) = KeyWords.Of(_keys[g]);
            parts[g] = (byte)((Unsafe.SizeOf<TKey>() <= sizeof(ulong) ? MergeHash.Of(low, seed) : MergeHash.Of(low, high, seed)) >> shift);
        }
    }

    internal override GroupKeys ForPart(TableArrays? account = null)
    {
        _lentParts = true;
        return new PackedKeys<TKey>(_shapes, _facts, _parts);
    }

    internal override bool Spills => Array.TrueForAll(_parts, part => part.Spills);

    /// <summary>
    /// By the hash of the columns' values, not of the word: a lane's numbers of its columns' values are
    /// its own, and each table it empties numbers them again (<see cref="Hashes"/>).
    /// </summary>
    internal override void Sections(Span<byte> sections)
    {
        // A block of the pool, as the merge's maps are: a lane spills when its memory runs out, and an array of its groups
        // made then was the heap's, past the query's count.
        Block<ulong> hashes = Buffers.Blocks.Rent<ulong>(Math.Max(Count, 1));
        try
        {
            Hashes(hashes.AsSpan(0, Count));
            for (int g = 0; g < Count; g++)
            {
                sections[g] = (byte)(hashes[g] >> (64 - SpillRun.SectionBits));
            }
        }
        finally
        {
            Buffers.Blocks.Return(hashes);
        }
    }

    /// <summary>Each column's hash of the group's value, 0 for its null, folded into the next's: the same for one tuple in every lane, whatever its numbers.</summary>
    internal override void Hashes(Span<ulong> hashes)
    {
        // Every column's hashes in one block of the pool, a column after the other.
        using Scratch<int> startScratch = new(_parts.Length + 1, stackalloc int[StackParts + 1]);
        Span<int> starts = startScratch.Span;
        for (int p = 0; p < _parts.Length; p++)
        {
            starts[p + 1] = starts[p] + _parts[p].Count;
        }

        Block<ulong> parts = Buffers.Blocks.Rent<ulong>(Math.Max(starts[^1], 1));
        try
        {
            for (int p = 0; p < _parts.Length; p++)
            {
                _parts[p].Hashes(parts.AsSpan(starts[p], _parts[p].Count));
            }

            for (int g = 0; g < Count; g++)
            {
                ulong hash = parts[starts[0] + Id(_keys[g], 0)];
                for (int p = 1; p < _parts.Length; p++)
                {
                    hash = MergeHash.Of(hash, parts[starts[p] + Id(_keys[g], p)], MergeHash.Seed);
                }

                hashes[g] = hash;
            }
        }
        finally
        {
            Buffers.Blocks.Return(parts);
        }
    }

    /// <summary>
    /// Each column's values, a column after the other: how many distinct values the groups hold of it, those values as its
    /// index writes them, then each group's place among them. A column's index writes distinct groups, its null at one
    /// place, a null past it skipped or written as a value. Written once a tuple, two tuples that shared a column's null
    /// had the second read as the column's next value: the read ran past the section's end, or gave the tuple's rows to
    /// another group, under a process held to 768 MiB (2026-11-15).
    /// </summary>
    internal override void WriteKeys(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        int count = groups.Length;
        Scratch.Grow(ref _partIds, 2 * count);
        Span<int> distinct = _partIds.AsSpan(0, count);
        Span<int> places = _partIds.AsSpan(count, count);
        for (int p = 0; p < _parts.Length; p++)
        {
            int most = 0;
            for (int i = 0; i < count; i++)
            {
                most = Math.Max(most, Id(_keys[groups[i]], p) + 1);
            }

            if (_placeOf.Length < most)
            {
                Scratch.Grow(ref _placeOf, most);
                _placeOf.AsSpan(0, _placeOf.Length).Fill(-1);
            }

            Span<int> placeOf = _placeOf.AsSpan(0, most);
            int values = 0;
            for (int i = 0; i < count; i++)
            {
                int id = Id(_keys[groups[i]], p);
                if (placeOf[id] < 0)
                {
                    placeOf[id] = values;
                    distinct[values++] = id;
                }

                places[i] = placeOf[id];
            }

            buffer.Write(values);
            _parts[p].WriteKeys(distinct[..values], buffer);
            MemoryMarshal.AsBytes(places).CopyTo(buffer.Take(count * sizeof(int)));
            foreach (int id in distinct[..values])
            {
                placeOf[id] = -1;
            }
        }
    }

    internal override void ReadKeys(ref SpillReader reader, Span<int> groups)
    {
        int count = groups.Length;
        Scratch.Grow(ref _partIds, (_parts.Length + 2) * count);
        Span<int> ids = _partIds.AsSpan(0, _parts.Length * count);
        Span<int> values = _partIds.AsSpan(_parts.Length * count, count);
        Span<int> places = _partIds.AsSpan((_parts.Length + 1) * count, count);
        for (int p = 0; p < _parts.Length; p++)
        {
            int distinct = reader.Read<int>();
            _parts[p].ReadKeys(ref reader, values[..distinct]);
            reader.Read(places);
            Span<int> part = ids.Slice(p * count, count);
            for (int i = 0; i < count; i++)
            {
                part[i] = values[places[i]];
            }
        }

        using Scratch<int> tupleScratch = new(_parts.Length, stackalloc int[StackParts]);
        Span<int> tuple = tupleScratch.Span;
        for (int i = 0; i < count; i++)
        {
            for (int p = 0; p < _parts.Length; p++)
            {
                tuple[p] = ids[(p * count) + i];
            }

            groups[i] = Lookup(Pack(tuple));
        }
    }

    /// <summary>Its columns' indexes hashed too, the statistics' bounds left out: a part holds values from all over each column's span.</summary>
    internal override GroupKeys ForSpill(TableArrays? account) => new PackedKeys<TKey>(_shapes, facts: null, account: account);

    /// <summary>The words' array, the slots at most half full, and each column's index, a new value a new group at most.</summary>
    internal override long GrowthFor(int more)
    {
        long bytes = TableGrowth.Of(Count, more, _keys.Length, _keys.Length, Unsafe.SizeOf<TKey>())
            + TableGrowth.Of(Count, more, _words.Length, _words.Length / 2, sizeof(uint));
        foreach (GroupKeys part in _parts)
        {
            bytes += part.GrowthFor(more);
        }

        return bytes;
    }

    internal override void Reserve(int groups)
    {
        if (_keys.Length < groups)
        {
            TableArrays.Resize(_account, ref _keys, groups);
        }

        int slots = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(32, groups * 2));
        if (_words.Length < slots)
        {
            Rehash(slots);
        }
    }

    internal override void ReserveAllNew(int groups)
    {
        _doublesUpTo = groups;
        if (_keys.Length < groups / 2)
        {
            TableArrays.Resize(_account, ref _keys, groups / 2);
        }

        int slots = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(32, groups * 2));
        if (_words.Length < slots)
        {
            Rehash(slots);
        }
    }

    // The length the words' array doubles to at most, once a lane reserved the room of first rows all
    // new (ReserveAllNew).
    private int _doublesUpTo = int.MaxValue;

    internal override int CompareKeys(GroupKeys other, int a, int b, int component) =>
        _parts[component].CompareKeys(Id(_keys[a], component), Id(((PackedKeys<TKey>)other)._keys[b], component), 0);

    /// <summary>
    /// The indexes of the columns of every partition merged into this one's, an item per column, then
    /// each partition's words rewritten with their numbers there, an item per partition, on lanes of the
    /// session's: the indexes are merged once, not once per part of the merge.
    /// </summary>
    internal override async Task RebaseAsync(GroupKeys[] partitions, Execution.LaneBudget lanes, int degree, CancellationToken cancellationToken)
    {
        _lentParts = true;

        // Each partition's maps of its columns' numbers in blocks of the pool, given back once every word is rewritten:
        // arrays of a lane and a column each, made as the lanes' tables are merged, were the heap's.
        Block<int>[][] maps = new Block<int>[partitions.Length][];
        for (int l = 1; l < partitions.Length; l++)
        {
            maps[l] = new Block<int>[_parts.Length];
        }

        try
        {
            await Execution.Lanes.ForAsync(
                lanes, _parts.Length, degree,
                part =>
                {
                    for (int l = 1; l < partitions.Length; l++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        GroupKeys from = ((PackedKeys<TKey>)partitions[l])._parts[part];
                        Block<int> map = maps[l][part] = Buffers.Blocks.Rent<int>(Math.Max(from.Count, 1));
                        from.MergeInto(_parts[part], map.AsSpan(0, from.Count));
                    }
                },
                cancellationToken).ConfigureAwait(false);

            await Execution.Lanes.ForAsync(
                lanes, partitions.Length - 1, degree,
                item => ((PackedKeys<TKey>)partitions[item + 1]).Rewrite(maps[item + 1], _parts),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            for (int l = 1; l < partitions.Length; l++)
            {
                foreach (Block<int> map in maps[l])
                {
                    Buffers.Blocks.Return(map);
                }
            }
        }
    }

    /// <summary>Every word with each part's number taken through <paramref name="maps"/>, and the indexes of the columns those numbers are in.</summary>
    private void Rewrite(Block<int>[] maps, GroupKeys[] parts)
    {
        using Scratch<int> idScratch = new(_parts.Length, stackalloc int[StackParts]);
        Span<int> ids = idScratch.Span;
        for (int g = 0; g < Count; g++)
        {
            for (int p = 0; p < _parts.Length; p++)
            {
                ids[p] = maps[p][Id(_keys[g], p)];
            }

            _keys[g] = Pack(ids);
        }

        // Its own slots and table no longer find the words; a rebased index is read, not assigned.
        parts.CopyTo(_parts, 0);
        _ownsParts = false;
        DropTable();
    }

    internal override Func<int, T> Reader<T>(int component)
    {
        Func<int, T> part = _parts[component].Reader<T>(0);
        return group => part(Id(_keys[group], component));
    }

    internal override void Append(int component, ColumnStore store, ReadOnlySpan<int> groups)
    {
        Scratch.Grow(ref _partIds, groups.Length);
        for (int i = 0; i < groups.Length; i++)
        {
            _partIds[i] = Id(_keys[groups[i]], component);
        }

        _parts[component].Append(0, store, _partIds.AsSpan(0, groups.Length));
    }

    internal override bool Orders(int component) => _parts[component].Orders(0);

    internal override bool IsNullKey(int group, int component) => _parts[component].IsNullKey(Id(_keys[group], component), 0);

    internal override int CompareKeys(int a, int b, int component) =>
        _parts[component].CompareKeys(Id(_keys[a], component), Id(_keys[b], component), 0);

    /// <summary>The column's index's, a run of the groups' numbers there at a time.</summary>
    internal override bool TryOrderKeys(ReadOnlySpan<int> groups, int component, Span<ulong> into, out bool nulls)
    {
        nulls = false;
        Span<int> ids = stackalloc int[256];
        for (int start = 0; start < groups.Length; start += ids.Length)
        {
            ReadOnlySpan<int> run = groups.Slice(start, Math.Min(ids.Length, groups.Length - start));
            for (int i = 0; i < run.Length; i++)
            {
                ids[i] = Id(_keys[run[i]], component);
            }

            if (!_parts[component].TryOrderKeys(ids[..run.Length], 0, into.Slice(start, run.Length), out bool some))
            {
                return false;
            }

            nulls |= some;
        }

        return true;
    }

    internal override bool Texts(int component) => _parts[component].Texts(0);

    internal override ReadOnlySpan<byte> TextOf(int group, int component, Span<byte> buffer) =>
        _parts[component].TextOf(Id(_keys[group], component), 0, buffer);

    /// <summary>The group of a word, added when it is new.</summary>
    private int Lookup(TKey key)
    {
        // A slot's hash bits first, as RawKeys: a new tuple finds its free slot without reading a word, where it read the
        // word of each group its chain passed.
        Block<uint> slots = _words;
        int bits = BitOperations.Log2((uint)slots.Length);
        uint mask = (uint)slots.Length - 1;
        uint top = (uint)(Hash(key) >> 32);
        uint at = top >> (32 - bits);
        uint tagged = top << bits;
        while (true)
        {
            uint seen = slots[at];
            if (seen == 0)
            {
                break;
            }

            if ((seen & ~mask) == tagged)
            {
                int group = (int)(seen & mask) - 1;
                if (_keys[group].Equals(key))
                {
                    return group;
                }
            }

            at = (at + 1) & mask;
        }

        if (Count == _keys.Length)
        {
            TableArrays.Resize(_account, ref _keys, DoubledUpTo(Count, _doublesUpTo));
        }

        int added = Count++;
        _keys[added] = key;
        slots[at] = tagged | (uint)Count;
        if (Count * 2 > slots.Length)
        {
            Rehash(Doubled(slots.Length));
        }

        return added;
    }

    /// <summary>The slots at <paramref name="length"/>, every group placed again from its word.</summary>
    private void Rehash(int length)
    {
        Block<uint> slots = _words;
        if (slots.Length == length)
        {
            slots.Clear();
        }
        else
        {
            slots = _account.Rent<uint>(length, zeroed: true);
            _account.Return(_words);
        }

        int bits = BitOperations.Log2((uint)length);
        uint mask = (uint)length - 1;
        for (int g = 0; g < Count; g++)
        {
            uint top = (uint)(Hash(_keys[g]) >> 32);
            uint at = top >> (32 - bits);
            while (slots[at] != 0)
            {
                at = (at + 1) & mask;
            }

            slots[at] = (top << bits) | (uint)(g + 1);
        }

        _words = slots;
    }

    /// <summary>A word's hash, whose top bits are its home slot: the word itself, mixed already, or a wide one's halves mixed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Hash(TKey key)
    {
        if (typeof(TKey) == typeof(ulong))
        {
            return Unsafe.BitCast<TKey, ulong>(key);
        }

        if (typeof(TKey) == typeof(PackedTuple))
        {
            PackedTuple tuple = Unsafe.BitCast<TKey, PackedTuple>(key);
            ulong mixed = tuple.A * Odd;
            mixed = (mixed ^ tuple.B) * Odd;
            mixed = (mixed ^ tuple.C) * Odd;
            return (mixed ^ tuple.D) * Odd;
        }

        UInt128 wide = Unsafe.BitCast<TKey, UInt128>(key);
        return (((ulong)wide * Odd) ^ (ulong)(wide >> 64)) * Odd;
    }

    /// <summary><see cref="Hash"/>, as the windows of rows read it (<see cref="WordSlots"/>).</summary>
    private readonly struct WordHash : IWordHash<TKey>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong Of(TKey word) => Hash(word);
    }

    /// <summary>The inverse of an odd number modulo 2^64, by Newton's iteration: each step doubles the bits it holds.</summary>
    private static ulong Invert(ulong odd)
    {
        ulong inverse = odd;
        for (int step = 0; step < 6; step++)
        {
            inverse *= 2 - (odd * inverse);
        }

        return inverse;
    }
}

/// <summary>
/// The word of a key of five to eight parts (<see cref="PackedKeys{TKey}"/>): their numbers, 32 bits each,
/// two to a word of 64, the first parts in <see cref="A"/>; zero past the last part.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct PackedTuple : IEquatable<PackedTuple>
{
    internal readonly ulong A;
    internal readonly ulong B;
    internal readonly ulong C;
    internal readonly ulong D;

    internal PackedTuple(ulong a, ulong b, ulong c, ulong d)
    {
        A = a;
        B = b;
        C = c;
        D = d;
    }

    /// <summary>The number of part <paramref name="part"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int Id(int part)
    {
        ulong word = (part >> 1) switch
        {
            0 => A,
            1 => B,
            2 => C,
            _ => D,
        };

        return (int)(uint)(word >> (32 * (part & 1)));
    }

    public bool Equals(PackedTuple other) => A == other.A && B == other.B && C == other.C && D == other.D;

    public override bool Equals(object? obj) => obj is PackedTuple other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(A, B, C, D);
}
