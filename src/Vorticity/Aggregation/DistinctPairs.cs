using System;
using System.Runtime.CompilerServices;
using Vorticity.Buffers;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The (group, value) pairs of a distinct count of fixed-width values, each once: the pairs in the order
/// they came, found by an open-addressing table of their numbers, each
/// chained to the pair its group met before. A group's pairs are read without reading another's: a
/// merge of some groups, a part of a parallel merge, reads theirs alone, where a set of pairs read
/// every pair of every group for each part; keeping a few groups, as a streaming group by does, reads
/// their pairs alone and holds no other, in arrays of the size the most pairs held at once took.
/// </summary>
/// <remarks>
/// A pair takes its value, its group and the number of its group's pair before it, and a slot of
/// four bytes at most half full: 24 bytes for a <see cref="long"/>, where a set's entry and bucket
/// took 28. The slots probe linearly, under <see cref="DistinctEntry{TValue}.Hash"/>, whose seeds no
/// column can aim at.
/// </remarks>
internal sealed class DistinctPairs<TValue>
    where TValue : unmanaged, IEquatable<TValue>
{
    // The first blocks made at their size, as a table's first arrays were: given back, they join the pool; a table never
    // released leaves them to the collector, never taking the pool's for good.
    private Block<Pair> _pairs = Blocks.Allocate<Pair>(16);

    // A pair's number plus one, read only where its slot's tag agrees: a power of two of them, at most half full.
    private Block<int> _slots = Blocks.Allocate<int>(32);

    // Each slot's tag, 0 for none: its top bit set over the top seven bits of the pair's hash, read
    // first, so that a new pair finds its free slot without reading the pairs its chain passes.
    private Block<byte> _tags = Blocks.Allocate<byte>(32);

    // Each group's last pair, its number plus one, 0 for a group with none.
    private Block<int> _first;

    private int _count;

    // The blocks the last Keep moved the pairs out of, which the next moves them into (Keep).
    private Block<Pair> _sparePairs;
    private Block<int> _spareSlots;
    private Block<byte> _spareTags;
    private Block<int> _spareFirst;

    // The account its blocks grow under, the query's memory's.
    private TableArrays _account = TableArrays.Uncounted;

    /// <summary>The account the pairs' blocks grow under from now on; none counts nothing.</summary>
    internal void Govern(TableArrays? account) => _account = account ?? TableArrays.Uncounted;

    /// <summary>Gives the pairs' blocks back to their account: the pairs are let go, and read no more.</summary>
    internal void Release()
    {
        Give(_pairs, _slots, _tags, _first);
        Give(_sparePairs, _spareSlots, _spareTags, _spareFirst);
        _pairs = default;
        _slots = default;
        _tags = default;
        _first = default;
        _sparePairs = default;
        _spareSlots = default;
        _spareTags = default;
        _spareFirst = default;
        _count = 0;
    }

    /// <summary>The pairs held.</summary>
    internal int Count => _count;

    /// <summary>The bytes the pairs and their slots, at most half full, would take more were <paramref name="more"/> new pairs to come.</summary>
    internal long GrowthFor(int more) =>
        TableGrowth.Of(_count, more, _pairs.Length, _pairs.Length, Unsafe.SizeOf<Pair>()) + TableGrowth.Of(_count, more, _tags.Length, _tags.Length / 2, sizeof(byte) + sizeof(int));

    /// <summary>The bytes of the pairs, the slots and the groups' chains, at their capacity, and of the arrays kept for the next <see cref="Keep"/>.</summary>
    internal long Footprint =>
        ((long)(_pairs.Length + _sparePairs.Length) * Unsafe.SizeOf<Pair>())
        + ((long)(_slots.Length + _first.Length + _spareSlots.Length + _spareFirst.Length) * sizeof(int))
        + _tags.Length + _spareTags.Length;

    /// <summary>Makes room for the chains of groups up to <paramref name="groups"/>.</summary>
    internal void EnsureGroups(int groups)
    {
        if (groups > _first.Length)
        {
            TableArrays.Resize(_account, ref _first, Scratch.Capacity(groups, _first.Length));
        }
    }

    /// <summary>Adds the pair (<paramref name="group"/>, <paramref name="value"/>); whether it was new.</summary>
    internal bool Add(int group, TValue value) => Add(group, value, chained: true);

    /// <summary>
    /// Adds the pairs (<c>groups[i]</c>, <c>values[i]</c>), each new one counted at its group in <paramref name="counts"/>.
    /// </summary>
    internal void AddMany(ReadOnlySpan<int> groups, ReadOnlySpan<TValue> values, Span<long> counts)
    {
        for (int i = 0; i < groups.Length; i++)
        {
            if (Add(groups[i], values[i], chained: true))
            {
                counts[groups[i]]++;
            }
        }
    }

    /// <summary>
    /// Adds the pair (<paramref name="group"/>, <paramref name="value"/>) to a table that only counts them, its groups' chains
    /// not kept: no room for them asked (<see cref="EnsureGroups"/>), and no pair of it walked by its group after; whether it
    /// was new.
    /// </summary>
    internal bool AddCounted(int group, TValue value) => Add(group, value, chained: false);

    private bool Add(int group, TValue value, bool chained)
    {
        // The tags first: a new pair, every row of a count of
        // distinct values that are distinct, reads no pair of its chain, each a miss to memory.
        Block<byte> tags = _tags;
        int mask = tags.Length - 1;
        int shift = Shift(tags.Length);
        ulong spread = Spread(group, value);
        int at = (int)(spread >> shift);
        byte tag = Tag(spread, shift);
        Block<Pair> pairs = _pairs;
        while (true)
        {
            byte seen = tags[at];
            if (seen == 0)
            {
                break;
            }

            if (seen == tag)
            {
                ref Pair pair = ref pairs[_slots[at] - 1];
                if (pair.Group == group && pair.Value.Equals(value))
                {
                    return false;
                }
            }

            at = (at + 1) & mask;
        }

        if (_count == pairs.Length)
        {
            TableArrays.Resize(_account, ref _pairs, GroupKeys.Doubled(_count));
            pairs = _pairs;
        }

        if (chained)
        {
            pairs[_count] = new Pair { Value = value, Group = group, Next = _first[group] };
            _first[group] = ++_count;
        }
        else
        {
            pairs[_count] = new Pair { Value = value, Group = group };
            ++_count;
        }

        tags[at] = tag;
        _slots[at] = _count;
        if (_count * 2 > tags.Length)
        {
            Rehash(GroupKeys.Doubled(tags.Length));
        }

        return true;
    }

    /// <summary>
    /// An odd number the pair's hash is multiplied by, its home and tag the product's top bits. The hash
    /// adds the group to the low bits of a value's: one value's pairs over a thousand groups, their low
    /// bits in a row, filled runs of slots that linear probing walked to their end, 34 s for a count of
    /// 8.6M distinct values by a thousand keys, where a million keys took 1.6. The product spreads them
    /// over the table.
    /// </summary>
    private const ulong Spreading = 0x9E37_79B9_7F4A_7C15UL;

    /// <summary>The shift that leaves a product's home among <paramref name="length"/> slots, a power of two.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Shift(int length) => 64 - System.Numerics.BitOperations.Log2((uint)length);

    /// <summary>The slot the pair (<paramref name="group"/>, <paramref name="value"/>) starts from among <paramref name="length"/>, a power of two.</summary>
    internal static int HomeOf(int group, TValue value, int length) => (int)(Spread(group, value) >> Shift(length));

    /// <summary>The pair's hash times <see cref="Spreading"/>: its home is the top bits, its tag the seven below.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Spread(int group, TValue value) => DistinctEntry<TValue>.Hash(group, value) * Spreading;

    /// <summary>A slot's tag: its top bit, so that none is zero, over the seven bits of the product below the home's.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Tag(ulong spread, int shift) => (byte)(0x80 | (spread >> (shift - 7)));

    /// <summary>Adds every pair of <paramref name="other"/>, its group <c>g</c> as <c>map[g]</c>, in the order they lie; each new one counted at its group.</summary>
    internal void MergeAll(DistinctPairs<TValue> other, ReadOnlySpan<int> map, Span<long> counts)
    {
        Block<Pair> pairs = other._pairs;
        for (int number = 0; number < other._count; number++)
        {
            int group = map[pairs[number].Group];
            if (Add(group, pairs[number].Value))
            {
                counts[group]++;
            }
        }
    }

    /// <summary>Adds the pairs of group <paramref name="from"/> of <paramref name="other"/> as group <paramref name="into"/>, its chain alone read.</summary>
    /// <returns>The pairs that were new.</returns>
    internal int MergeGroup(DistinctPairs<TValue> other, int from, int into)
    {
        if (from >= other._first.Length)
        {
            return 0;
        }

        int added = 0;
        Block<Pair> pairs = other._pairs;
        for (int number = other._first[from]; number != 0; number = pairs[number - 1].Next)
        {
            added += Add(into, pairs[number - 1].Value) ? 1 : 0;
        }

        return added;
    }

    /// <summary>Adds the values of group <paramref name="from"/> to <paramref name="set"/>, its chain alone read; the values that were new.</summary>
    internal int AddTo(DistinctValues<TValue> set, int from)
    {
        if (from >= _first.Length)
        {
            return 0;
        }

        int added = 0;
        Block<Pair> pairs = _pairs;
        for (int number = _first[from]; number != 0; number = pairs[number - 1].Next)
        {
            added += set.Add(pairs[number - 1].Value) ? 1 : 0;
        }

        return added;
    }

    /// <summary>Writes the values of group <paramref name="group"/>, its chain alone read; the values written.</summary>
    internal int WriteGroup(int group, SpillBuffer buffer)
    {
        if (group >= _first.Length)
        {
            return 0;
        }

        int written = 0;
        Block<Pair> pairs = _pairs;
        for (int number = _first[group]; number != 0; number = pairs[number - 1].Next)
        {
            buffer.Write(pairs[number - 1].Value);
            written++;
        }

        return written;
    }

    /// <summary>The group of pair <paramref name="number"/>.</summary>
    internal int GroupAt(int number) => _pairs[number].Group;

    /// <summary>The value of pair <paramref name="number"/>.</summary>
    internal TValue ValueAt(int number) => _pairs[number].Value;

    /// <summary>The last pair <paramref name="group"/> met, -1 for a group with none: where a walk of its chain starts (<see cref="Before"/>).</summary>
    internal int LastOf(int group) => group < _first.Length ? _first[group] - 1 : -1;

    /// <summary>The pair the group of pair <paramref name="number"/> met before it, -1 for its first.</summary>
    internal int Before(int number) => _pairs[number].Next - 1;

    /// <summary>
    /// Puts <paramref name="value"/> in place of the value of pair <paramref name="number"/>, whose slot stays the old
    /// value's: once every value is put, the pairs are read by their numbers, or found again past <see cref="PlaceAgain"/>.
    /// </summary>
    internal void SetValueAt(int number, TValue value) => _pairs[number].Value = value;

    /// <summary>Every pair placed again, under the values put in place of theirs (<see cref="SetValueAt"/>).</summary>
    internal void PlaceAgain() => Rehash(_tags.Length);

    /// <summary>
    /// Each pair's part, into <paramref name="partOf"/>, of <see cref="Count"/> entries: the top bits past
    /// <paramref name="shift"/> of its hash under its group's target <c>map[g]</c>, so that the same pair in every lane falls
    /// in one part; or, with <paramref name="byGroup"/>, of its group's target alone, every pair of a group from every lane
    /// in one part, which owns the group (<see cref="PairedParts.CutAsync"/>).
    /// </summary>
    /// <returns>Where each part's pairs start once placed, then the end.</returns>
    internal int[] PartsOf(ReadOnlySpan<int> map, int shift, int parts, bool byGroup, int[] partOf)
    {
        int[] starts = new int[parts + 1];
        Block<Pair> pairs = _pairs;
        for (int number = 0; number < _count; number++)
        {
            int target = map[pairs[number].Group];
            int part = byGroup
                ? (int)(((ulong)(uint)target * Spreading) >> shift)
                : (int)(DistinctEntry<TValue>.Hash(target, pairs[number].Value) >> shift);
            partOf[number] = part;
            starts[part + 1]++;
        }

        for (int part = 0; part < parts; part++)
        {
            starts[part + 1] += starts[part];
        }

        return starts;
    }

    /// <summary>
    /// Forgets every pair, the arrays kept at their length and the spares a <see cref="Keep"/> left given
    /// back: a table emptied into a spill, which the next fills to the same size.
    /// </summary>
    internal void Clear()
    {
        Give(_sparePairs, _spareSlots, _spareTags, _spareFirst);
        _sparePairs = default;
        _spareSlots = default;
        _spareTags = default;
        _spareFirst = default;
        _tags.Clear();
        _first.Clear();
        _count = 0;
    }

    /// <summary>
    /// Keeps the pairs of <paramref name="groups"/> alone, group <c>groups[i]</c> becoming group
    /// <c>i</c>: their chains read, and nothing else, into arrays their size.
    /// </summary>
    internal void Keep(ReadOnlySpan<int> groups)
    {
        Block<Pair> pairs = _pairs;
        Block<int> first = _first;
        int kept = 0;
        foreach (int group in groups)
        {
            for (int number = first[group]; number != 0; number = pairs[number - 1].Next)
            {
                kept++;
            }
        }

        // The arrays keep the size they reached: a streaming group by keeps its open groups a batch at a
        // time, and fitted to them, the slots and the pairs grew back by doubling every batch, a third of
        // the cycles of the distinct users of each of 365 days. Their
        // bytes stay those of the most pairs held at once. The pairs move into the arrays the Keep before
        // moved them out of, and leave theirs to the next: arrays new at every batch cost those 365 days
        // 850 MiB of the large object heap and 77 full collections a query at one lane, and a fifth of
        // its time (232 ms against 185).
        Block<int> slots = _slots;
        Block<byte> tags = _tags;
        int length = (int)Math.Max(Math.Max(32, System.Numerics.BitOperations.RoundUpToPowerOf2((uint)(2 * kept + 1))), slots.Length);
        _pairs = Spare(ref _sparePairs, Math.Max(16, Math.Max(kept, pairs.Length)), exact: false, zeroed: false);
        _slots = Spare(ref _spareSlots, length, exact: true, zeroed: false);
        _tags = Spare(ref _spareTags, length, exact: true, zeroed: true);
        _first = Spare(ref _spareFirst, Math.Max(16, groups.Length), exact: false, zeroed: true);
        _count = 0;
        for (int i = 0; i < groups.Length; i++)
        {
            for (int number = first[groups[i]]; number != 0; number = pairs[number - 1].Next)
            {
                Add(i, pairs[number - 1].Value);
            }
        }

        _sparePairs = pairs;
        _spareSlots = slots;
        _spareTags = tags;
        _spareFirst = first;
    }

    /// <summary>
    /// The block kept for <paramref name="length"/> elements, that length exactly when <paramref name="exact"/>
    /// or at least, zeroed when <paramref name="zeroed"/>; a new one, zeroed, when it does not fit, the kept
    /// one given back. A slot is read only where its tag is set: the slots are not zeroed.
    /// </summary>
    private Block<T> Spare<T>(ref Block<T> spare, int length, bool exact, bool zeroed)
        where T : unmanaged
    {
        Block<T> block = spare;
        spare = default;
        if (exact ? block.Length == length : block.Length >= length)
        {
            if (zeroed)
            {
                block.Clear();
            }

            return block;
        }

        _account.Return(block);
        return _account.Rent<T>(length, zeroed: true);
    }

    /// <summary>Gives a set of the pairs' blocks back to their account.</summary>
    private void Give(Block<Pair> pairs, Block<int> slots, Block<byte> tags, Block<int> first)
    {
        _account.Return(pairs);
        _account.Return(slots);
        _account.Return(tags);
        _account.Return(first);
    }

    /// <summary>The slots at <paramref name="length"/>, a power of two, every pair placed again.</summary>
    private void Rehash(int length)
    {
        Block<int> old = _slots;
        Block<byte> oldTags = _tags;
        Block<byte> tags = _account.Rent<byte>(length, zeroed: true);
        Block<int> slots = _account.Rent<int>(length, zeroed: false);
        int mask = length - 1;
        int shift = Shift(length);
        Block<Pair> pairs = _pairs;
        for (int number = 0; number < _count; number++)
        {
            ulong spread = Spread(pairs[number].Group, pairs[number].Value);
            int at = (int)(spread >> shift);
            while (tags[at] != 0)
            {
                at = (at + 1) & mask;
            }

            tags[at] = Tag(spread, shift);
            slots[at] = number + 1;
        }

        _slots = slots;
        _tags = tags;
        _account.Return(old);
        _account.Return(oldTags);
    }

    /// <summary>A value, the group that saw it, and the number plus one of that group's pair before it.</summary>
    private struct Pair
    {
        public TValue Value;
        public int Group;
        public int Next;
    }
}

/// <summary>
/// One of the passes a merge of spilled distinct pairs takes when a part's pairs do not fit its budget at once: pass
/// <see cref="Pass"/> of <see cref="Passes"/> keeps the values whose hash falls in its share, the same share for every
/// group and every run, so that each (group, value) pair is counted in one pass alone and a group's count is the sum of
/// the passes'. One pass keeps every value.
/// </summary>
internal readonly record struct PairPass(int Pass, int Passes)
{
    // A seed of its own, so that the values a pass keeps do not gather in the homes of a table their pairs fill.
    private const ulong Seed = 0x6A09_E667_F3BC_C909UL;

    /// <summary>The one pass of a merge whose pairs fit: every value.</summary>
    internal static PairPass All => new PairPass(0, 1);

    /// <summary>Whether the merge takes one pass, which keeps every value.</summary>
    internal bool Whole => Passes == 1;

    /// <summary>Whether the pass keeps the value of hash <paramref name="hash"/> (<see cref="Of{TValue}"/>, <see cref="Of(ReadOnlySpan{byte})"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Keeps(ulong hash) => (int)(((hash >> 32) * (ulong)(uint)Passes) >> 32) == Pass;

    /// <summary>The hash a pass is chosen by, of a fixed-width value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Of<TValue>(TValue value)
        where TValue : unmanaged
    {
        (ulong low, ulong high) = KeyWords.Of(value);
        return KeyHash.SeededMix(KeyHash.Fold(low, high), Seed);
    }

    /// <summary>The hash a pass is chosen by, of a value of bytes.</summary>
    internal static ulong Of(ReadOnlySpan<byte> value) => KeyHash.SeededMix(KeyHash.Bytes(value), Seed);
}
