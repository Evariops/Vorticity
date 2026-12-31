using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Buffers;
using Vorticity.Paging;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>A value a group met, of a distinct count.</summary>
internal struct PairEntry<TValue>
    where TValue : unmanaged
{
    /// <summary>The value.</summary>
    internal TValue Value;

    /// <summary>The group.</summary>
    internal int Group;
}

/// <summary>
/// The (group, value) pairs of a distinct count whose rows nearly all bring a new one, as the rows gave them: laid one after
/// the other by part of their values' hash, a pair met twice laid twice, and made distinct a part at a time once every row is
/// read (<see cref="PairSet{TValue}"/>), in a table a private cache holds.
/// </summary>
/// <remarks>
/// A table of the pairs past that cache waited on memory at every row, twice for a slot it doubled, and once more for each
/// pair of each lane in the merge: two million rows of five thousand groups took a lane 170 ms, and four lanes 140. A pair's
/// part is its value's alone, not its group's: a value has one hash in every lane, where each lane numbers the groups its own
/// way.
/// </remarks>
internal sealed class LaidPairs<TValue>
    where TValue : unmanaged, IEquatable<TValue>
{
    /// <summary>The bits of a value's hash that name its part: as many streams written side by side as the first level of cache holds with room to spare.</summary>
    internal const int PartBits = 7;

    /// <summary>The parts.</summary>
    internal const int Parts = 1 << PartBits;

    // The pairs a part takes at a time, a chunk of a slab.
    private const int ChunkBits = 9;
    private const int Chunk = 1 << ChunkBits;

    private readonly TableArrays _account;

    // A slab is a page of the memory the pairs are counted in, a power of two of them.
    private readonly int _slabBits;
    private Block<PairEntry<TValue>>[] _slabs = [];
    private int _slabCount;

    // Each part's last pair, its number in the slabs, -1 for none; and, by chunk, the last pair of the chunk its part filled
    // before it.
    private Block<int> _last;
    private Block<int> _before;
    private int _chunks;

    /// <summary>No pair yet; the blocks grow under <paramref name="account"/>.</summary>
    /// <exception cref="NoRoomException">There is no room for the first of them.</exception>
    internal LaidPairs(TableArrays account)
    {
        _account = account;
        int page = account.Work?.PageBytes ?? MemoryEngine.LargestPage;
        _slabBits = Math.Max(ChunkBits, BitOperations.Log2((uint)(page / Unsafe.SizeOf<PairEntry<TValue>>())));
        _last = account.Rent<int>(Parts, zeroed: false);
        _last.Fill(-1);
    }

    /// <summary>The pairs laid, one met twice counted twice.</summary>
    internal long Count { get; private set; }

    /// <summary>The bytes of the slabs and of the parts' chunks.</summary>
    internal long Footprint => ((long)_slabCount * Unsafe.SizeOf<PairEntry<TValue>>() << _slabBits) + ((long)(_last.Length + _before.Length) * sizeof(int));

    /// <summary>The bytes <paramref name="pairs"/> pairs take laid, a chunk of each part's half empty, about.</summary>
    internal static long BytesOf(long pairs) => (pairs + (Parts * Chunk)) * Unsafe.SizeOf<PairEntry<TValue>>();

    /// <summary>The part of a value of hash <paramref name="hash"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int PartOf(ulong hash) => (int)(hash >> (64 - PartBits));

    /// <summary>Lays the pairs (<c>groups[i]</c>, <c>values[i]</c>), by their values' hash.</summary>
    /// <exception cref="NoRoomException">A chunk found no room: some of the pairs are laid, and laid again change nothing.</exception>
    internal void Add(ReadOnlySpan<int> groups, ReadOnlySpan<TValue> values)
    {
        values = values[..groups.Length];
        KeyHash.PairSeeds seeds = KeyHash.Seeds;
        Span<int> last = _last.AsSpan(0, Parts);
        for (int i = 0; i < groups.Length; i++)
        {
            TValue value = values[i];
            (ulong low, ulong high) = KeyWords.Of(value);
            Lay(last, PartOf(KeyHash.SeededPair(low, high, 0, in seeds)), groups[i], value);
        }
    }

    /// <summary>Lays <paramref name="values"/>, all of <paramref name="group"/>.</summary>
    /// <exception cref="NoRoomException">As <see cref="Add(ReadOnlySpan{int}, ReadOnlySpan{TValue})"/>.</exception>
    internal void Add(int group, ReadOnlySpan<TValue> values)
    {
        KeyHash.PairSeeds seeds = KeyHash.Seeds;
        Span<int> last = _last.AsSpan(0, Parts);
        foreach (TValue value in values)
        {
            (ulong low, ulong high) = KeyWords.Of(value);
            Lay(last, PartOf(KeyHash.SeededPair(low, high, 0, in seeds)), group, value);
        }
    }

    /// <summary>Lays the pairs (<c>groups[i]</c>, <c>values[i]</c>), the part of each value among <paramref name="parts"/> by its number: a text's.</summary>
    /// <exception cref="NoRoomException">As <see cref="Add(ReadOnlySpan{int}, ReadOnlySpan{TValue})"/>.</exception>
    internal void Add(ReadOnlySpan<int> groups, ReadOnlySpan<int> values, ReadOnlySpan<byte> parts)
    {
        values = values[..groups.Length];
        Span<int> last = _last.AsSpan(0, Parts);
        for (int i = 0; i < groups.Length; i++)
        {
            Lay(last, parts[values[i]], groups[i], Unsafe.BitCast<int, TValue>(values[i]));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Lay(Span<int> last, int part, int group, TValue value)
    {
        ref int lastOf = ref Unsafe.Add(ref MemoryMarshal.GetReference(last), part);
        int at = lastOf + 1;
        if ((at & (Chunk - 1)) == 0)
        {
            // None yet, or its chunk is full.
            at = NewChunk(part);
        }

        lastOf = at;

        // Within its slab whatever the number, a slab whole.
        Unsafe.Add(ref _slabs[at >> _slabBits].GetReference(), at & ((1 << _slabBits) - 1)) = new PairEntry<TValue> { Value = value, Group = group };
        Count++;
    }

    /// <summary>The first pair of a new chunk, <paramref name="part"/>'s next.</summary>
    private int NewChunk(int part)
    {
        int first = checked(_chunks << ChunkBits);
        if (_chunks == _before.Length)
        {
            TableArrays.Resize(_account, ref _before, Math.Max(Parts, 2 * _before.Length));
        }

        if (first >> _slabBits == _slabCount)
        {
            if (_slabCount == _slabs.Length)
            {
                Array.Resize(ref _slabs, Math.Max(4, 2 * _slabCount));
            }

            _slabs[_slabCount] = _account.Rent<PairEntry<TValue>>(1 << _slabBits, zeroed: false);
            _slabCount++;
        }

        _before[_chunks++] = _last[part];
        return first;
    }

    /// <summary>The pairs of part <paramref name="part"/>, a chunk at a time, the last ones first.</summary>
    internal Walk Of(int part) => new Walk(this, _last[part]);

    /// <summary>The pairs of a part, a run of them at a time.</summary>
    internal ref struct Walk(LaidPairs<TValue> of, int last)
    {
        private int _last = last;

        /// <summary>The next run; false past the last.</summary>
        internal bool Next(out ReadOnlySpan<PairEntry<TValue>> run)
        {
            if (_last < 0)
            {
                run = default;
                return false;
            }

            int first = _last & -Chunk;
            run = of._slabs[first >> of._slabBits].AsSpan(first & ((1 << of._slabBits) - 1), _last - first + 1);
            _last = of._before[first >> ChunkBits];
            return true;
        }
    }

    /// <summary>The first part <paramref name="share"/> holds, and the one past the last: parts are cut no finer.</summary>
    internal static (int From, int To) PartsOf(HashShare share)
    {
        int bits = PartBits - share.Bits;
        return bits >= 0 ? ((int)share.Prefix << bits, ((int)share.Prefix + 1) << bits) : ((int)(share.Prefix >> -bits), (int)(share.Prefix >> -bits) + 1);
    }

    /// <summary>Gives each group the number <paramref name="numbers"/> has for it.</summary>
    internal void Renumber(ReadOnlySpan<int> numbers)
    {
        for (int part = 0; part < Parts; part++)
        {
            Walk walk = Of(part);
            while (walk.Next(out ReadOnlySpan<PairEntry<TValue>> run))
            {
                foreach (ref readonly PairEntry<TValue> pair in run)
                {
                    Unsafe.AsRef(in pair).Group = numbers[pair.Group];
                }
            }
        }
    }

    /// <summary>Whether the pairs come back several times each, by those of the fullest part: a table would hold far fewer.</summary>
    internal bool Repeats()
    {
        int fullest = 0;
        long most = 0;
        for (int part = 0; part < Parts; part++)
        {
            long held = CountOf(part);
            (fullest, most) = held > most ? (part, held) : (fullest, most);
        }

        PairSet<TValue> distinct = new PairSet<TValue>(TableArrays.Uncounted);
        Walk walk = Of(fullest);
        while (walk.Next(out ReadOnlySpan<PairEntry<TValue>> run))
        {
            distinct.Add(run);
        }

        bool repeats = (long)distinct.Count * RowsPerPair < most;
        distinct.Release();
        return repeats;
    }

    /// <summary>The rows a pair may bring on average, of which a table would keep one.</summary>
    private const int RowsPerPair = 4;

    /// <summary>The pairs of part <paramref name="part"/>.</summary>
    internal int CountOf(int part)
    {
        int count = 0;
        Walk walk = Of(part);
        while (walk.Next(out ReadOnlySpan<PairEntry<TValue>> run))
        {
            count += run.Length;
        }

        return count;
    }

    /// <summary>
    /// The values of the parts <paramref name="share"/> holds, group after group, into <paramref name="values"/>; those of group
    /// <c>g</c> of <paramref name="groups"/> from <c>starts[g]</c> to <c>starts[g + 1]</c>.
    /// </summary>
    internal void Order(HashShare share, int groups, ref ScratchBlock<TValue> values, ref ScratchBlock<int> starts)
    {
        (int from, int to) = PartsOf(share);
        Scratch.Grow(ref starts, groups + 1);
        Span<int> at = starts.AsSpan(0, groups + 1);
        at.Clear();
        int count = 0;
        for (int part = from; part < to; part++)
        {
            Walk walk = Of(part);
            while (walk.Next(out ReadOnlySpan<PairEntry<TValue>> run))
            {
                foreach (ref readonly PairEntry<TValue> pair in run)
                {
                    at[pair.Group]++;
                }

                count += run.Length;
            }
        }

        // Where each group ends, which its values then fill backwards to where it starts.
        int sum = 0;
        foreach (ref int group in at)
        {
            group = sum += group;
        }

        Scratch.Grow(ref values, Math.Max(1, count));
        Span<TValue> into = values.AsSpan(0, count);
        for (int part = from; part < to; part++)
        {
            Walk walk = Of(part);
            while (walk.Next(out ReadOnlySpan<PairEntry<TValue>> run))
            {
                foreach (ref readonly PairEntry<TValue> pair in run)
                {
                    into[--at[pair.Group]] = pair.Value;
                }
            }
        }
    }

    /// <summary>Gives every block back.</summary>
    internal void Release()
    {
        for (int slab = 0; slab < _slabCount; slab++)
        {
            _account.Return(_slabs[slab]);
        }

        _account.Return(_last);
        _account.Return(_before);
        (_slabs, _slabCount, _chunks, _last, _before, Count) = ([], 0, 0, default, default, 0);
    }
}

/// <summary>
/// The (group, value) pairs of one share of the values, each once, whichever lane met it: a table that is counted
/// (<see cref="CountInto"/>), then emptied for the next share.
/// </summary>
/// <remarks>
/// The pairs lie one after the other, and a slot holds a pair's number and some bits of its hash: a table of a hundred
/// thousand pairs keeps its slots in a private cache, where slots that held the pairs did not.
/// </remarks>
internal sealed class PairSet<TValue>(TableArrays account)
    where TValue : unmanaged, IEquatable<TValue>
{
    private const int FirstPairs = 512;

    // The pairs, and where each hashes: a power of two of slots, twice the pairs there is room for, each a pair's number less
    // one, the bits above it those of the pair's hash below its home; 0 for none.
    private Block<PairEntry<TValue>> _pairs;
    private Block<uint> _slots;
    private int _count;

    /// <summary>The pairs.</summary>
    internal int Count => _count;

    /// <summary>The bytes it holds.</summary>
    internal long Footprint => ((long)_pairs.Length * Unsafe.SizeOf<PairEntry<TValue>>()) + ((long)_slots.Length * sizeof(uint));

    /// <summary>Room for <paramref name="pairs"/> pairs in all.</summary>
    /// <exception cref="NoRoomException">There is none: the pairs are as they were.</exception>
    internal void Reserve(int pairs)
    {
        int room = _slots.Length / 2;
        if (pairs <= room)
        {
            return;
        }

        room = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(FirstPairs, pairs));
        account.Ahead(Blocks.BytesFor<PairEntry<TValue>>(room) + Blocks.BytesFor<uint>(2 * room));
        Block<PairEntry<TValue>> grown = account.Rent<PairEntry<TValue>>(room, zeroed: false);
        Block<uint> slots = account.Rent<uint>(2 * room, zeroed: true);
        _pairs.AsSpan(0, _count).CopyTo(grown);
        account.Return(_pairs);
        account.Return(_slots);
        (_pairs, _slots) = (grown, slots);
        int mask = slots.Length - 1;
        int bits = BitOperations.Log2((uint)slots.Length);
        for (int number = 0; number < _count; number++)
        {
            uint hash = HashOf(grown[number].Group, grown[number].Value);
            int at = (int)(hash >> (32 - bits));
            while (slots[at] != 0)
            {
                at = (at + 1) & mask;
            }

            slots[at] = (hash << bits) | (uint)(number + 1);
        }
    }

    /// <summary>Adds the pairs of <paramref name="run"/>, each group as <paramref name="map"/> has it; as it is without one.</summary>
    /// <exception cref="NoRoomException">The table is to double, and has no room to: what was added stays.</exception>
    internal void Add(ReadOnlySpan<PairEntry<TValue>> run, ReadOnlySpan<int> map = default)
    {
        foreach (ref readonly PairEntry<TValue> pair in run)
        {
            Insert(map.IsEmpty ? pair.Group : map[pair.Group], pair.Value);
        }
    }

    /// <summary>Adds <paramref name="values"/> to <paramref name="group"/>.</summary>
    /// <exception cref="NoRoomException">As <see cref="Add(ReadOnlySpan{PairEntry{TValue}}, ReadOnlySpan{int})"/>.</exception>
    internal void Add(int group, ReadOnlySpan<TValue> values)
    {
        foreach (TValue value in values)
        {
            Insert(group, value);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Insert(int group, TValue value)
    {
        if (_count * 2 >= _slots.Length)
        {
            Reserve(Math.Max(FirstPairs, 2 * _count));
        }

        // A slot is below their number, a power of two, and a pair's number below theirs.
        ref uint slots = ref _slots.GetReference();
        ref PairEntry<TValue> pairs = ref _pairs.GetReference();
        uint mask = (uint)_slots.Length - 1;
        int bits = BitOperations.Log2((uint)_slots.Length);
        uint hash = HashOf(group, value);
        uint tag = hash << bits;
        uint at = hash >> (32 - bits);
        while (true)
        {
            ref uint slot = ref Unsafe.Add(ref slots, at);
            if (slot == 0)
            {
                Unsafe.Add(ref pairs, _count) = new PairEntry<TValue> { Value = value, Group = group };
                slot = tag | (uint)++_count;
                return;
            }

            if ((slot & ~mask) == tag)
            {
                ref readonly PairEntry<TValue> seen = ref Unsafe.Add(ref pairs, (slot & mask) - 1);
                if (seen.Group == group && seen.Value.Equals(value))
                {
                    return;
                }
            }

            at = (at + 1) & mask;
        }
    }

    // The pair's hash, not its value's, whose first bits every pair of the share has.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HashOf(int group, TValue value) => (uint)(DistinctPairs<TValue>.Spread(group, value) >> 32);

    /// <summary>Counts the pairs, each at its group in <paramref name="counts"/>, and forgets them.</summary>
    internal void CountInto(Span<long> counts)
    {
        foreach (ref readonly PairEntry<TValue> pair in _pairs.AsSpan(0, _count))
        {
            counts[pair.Group]++;
        }

        Clear();
    }

    /// <summary>Forgets the pairs, uncounted, its room kept.</summary>
    internal void Clear()
    {
        if (_count > 0)
        {
            _slots.Clear();
            _count = 0;
        }
    }

    /// <summary>Gives its blocks back.</summary>
    internal void Release()
    {
        account.Return(_pairs);
        account.Return(_slots);
        (_pairs, _slots, _count) = (default, default, 0);
    }
}
