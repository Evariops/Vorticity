using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The (group, value) pairs of a distinct count whose rows nearly all bring a new one, as the rows gave them: laid one after
/// the other by part of their values' hash, a pair met twice laid twice, and made distinct a part at a time once every row is
/// read (<see cref="CountAsync"/>), each part in a table a private cache holds.
/// </summary>
/// <remarks>
/// <para>
/// A table of the pairs (<see cref="DistinctPairs{TValue}"/>) past that cache waited on memory at every row, twice for a slot
/// it doubled, and once more for each pair of each lane in the merge, which followed a group's pairs from one to the next: two
/// million rows of five thousand groups took a lane 170 ms, and four lanes 140.
/// </para>
/// <para>
/// A pair's part is its value's alone, not its group's: a value has one hash in every lane, where each lane numbers the
/// groups its own way. A value many groups share lays them all in one part, which <see cref="Repeats"/> tells.
/// </para>
/// </remarks>
internal sealed class LaidPairs<TValue>
    where TValue : unmanaged, IEquatable<TValue>
{
    /// <summary>The bits of a value's hash that name its part.</summary>
    private const int PartBits = 7;

    /// <summary>The parts: as many streams written side by side as the first level of cache holds with room to spare.</summary>
    internal const int Parts = 1 << PartBits;

    // The pairs a part takes at a time, a chunk of a slab, and those of a slab: a part's pairs are copied nowhere as they grow.
    private const int ChunkBits = 10;
    private const int Chunk = 1 << ChunkBits;
    private const int SlabBits = 17;
    private const int Slab = 1 << SlabBits;

    /// <summary>The rows a pair may bring on average, of which a table would keep one.</summary>
    internal const int RowsPerPair = 4;

    /// <summary>How many times the pairs of the average part the fullest may hold.</summary>
    private const int Fullest = 4;

    private readonly TableArrays _account;
    private Block<Entry>[] _slabs = [];
    private int _slabCount;

    // Each part's last pair, its number in the slabs, -1 for none; and, by chunk, the last pair of the chunk its part filled
    // before it.
    private Block<int> _last;
    private Block<int> _before;
    private int _chunks;

    // The pairs at which the parts are looked at again (Repeats).
    private long _judged;

    // Whether each chunk's pairs are counted where the chunk before it was named (Unchain), then whether each slab's lie in the
    // order of their groups, their number where its first chunks' were (Order): the parts are walked no more.
    private bool _unchained;
    private bool _ordered;

    /// <summary>No pair yet; the blocks grow under <paramref name="account"/>.</summary>
    internal LaidPairs(TableArrays account)
    {
        _account = account;
        _last = account.Rent<int>(Parts, zeroed: false);
        _last.Fill(-1);
    }

    /// <summary>The pairs laid, one met twice counted twice.</summary>
    internal long Count { get; private set; }

    /// <summary>The bytes of the slabs and of the parts' chunks.</summary>
    internal long Footprint => ((long)_slabCount * Slab * Unsafe.SizeOf<Entry>()) + ((long)(_last.Length + _before.Length) * sizeof(int));

    /// <summary>The bytes <paramref name="pairs"/> pairs take laid, a chunk of each part's half empty.</summary>
    internal static long BytesOf(long pairs) => (pairs + (Parts * Chunk / 2)) * Unsafe.SizeOf<Entry>();

    /// <summary>The bytes the slabs would take more were <paramref name="more"/> pairs to come, every part starting a chunk at worst.</summary>
    internal long GrowthFor(int more)
    {
        long chunks = _chunks + Parts + (((long)more + Chunk - 1) >> ChunkBits);
        long slabs = (chunks + (Slab / Chunk) - 1) >> (SlabBits - ChunkBits);
        return (Math.Max(0, slabs - _slabCount) * Slab * Unsafe.SizeOf<Entry>()) + TableGrowth.Of(_chunks, (int)(chunks - _chunks), _before.Length, _before.Length, sizeof(int));
    }

    /// <summary>Lays the pairs (<c>groups[i]</c>, <c>values[i]</c>).</summary>
    internal void Add(ReadOnlySpan<int> groups, ReadOnlySpan<TValue> values)
    {
        values = values[..groups.Length];
        KeyHash.PairSeeds seeds = KeyHash.Seeds;
        Span<int> last = _last.AsSpan(0, Parts);
        for (int i = 0; i < groups.Length; i++)
        {
            Lay(last, groups[i], values[i], seeds);
        }

        Count += groups.Length;
    }

    /// <summary>Lays <paramref name="values"/>, all of <paramref name="group"/>.</summary>
    internal void Add(int group, ReadOnlySpan<TValue> values)
    {
        KeyHash.PairSeeds seeds = KeyHash.Seeds;
        Span<int> last = _last.AsSpan(0, Parts);
        foreach (TValue value in values)
        {
            Lay(last, group, value, seeds);
        }

        Count += values.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Lay(Span<int> last, int group, TValue value, in KeyHash.PairSeeds seeds)
    {
        (ulong low, ulong high) = KeyWords.Of(value);
        int part = (int)(KeyHash.SeededPair(low, high, 0, seeds) >> (64 - PartBits));
        ref int lastOf = ref Unsafe.Add(ref MemoryMarshal.GetReference(last), part);
        int at = lastOf + 1;
        if ((at & (Chunk - 1)) == 0)
        {
            // None yet, or its chunk is full.
            at = NewChunk(part);
        }

        lastOf = at;

        // Within its slab whatever the number, a slab whole.
        Unsafe.Add(ref _slabs[at >> SlabBits].GetReference(), at & (Slab - 1)) = new Entry { Value = value, Group = group };
    }

    /// <summary>The first pair of a new chunk, <paramref name="part"/>'s next.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int NewChunk(int part)
    {
        int first = checked(_chunks * Chunk);
        if (first >> SlabBits == _slabCount)
        {
            if (_slabCount == _slabs.Length)
            {
                Array.Resize(ref _slabs, Math.Max(4, 2 * _slabCount));
            }

            _slabs[_slabCount] = _account.Rent<Entry>(Slab, zeroed: false);
            _slabCount++;
        }

        if (_chunks == _before.Length)
        {
            TableArrays.Resize(_account, ref _before, Math.Max(Slab / Chunk, 2 * _chunks));
        }

        _before[_chunks++] = _last[part];
        return first;
    }

    /// <summary>
    /// The pairs of <paramref name="other"/>, another lane's, held here from now on, its group <c>g</c> as <c>map[g]</c>: its
    /// slabs change hands, copied nowhere, and it holds none. A value has one part in every lane, whose chunks follow.
    /// </summary>
    internal void Take(LaidPairs<TValue> other, ReadOnlySpan<int> map)
    {
        ThrowIfUnchained();
        other.ThrowIfUnchained();

        // Past the slabs there are: the chunks the last of them has left hold nothing.
        int past = _slabCount * (Slab / Chunk);
        int chunks = past + other._chunks;
        int shift = checked(chunks * Chunk) - (other._chunks * Chunk);
        if (chunks > _before.Length)
        {
            TableArrays.Resize(_account, ref _before, Math.Max(chunks, 2 * _chunks));
        }

        _before.AsSpan(_chunks, chunks - _chunks).Clear();
        for (int part = 0; part < Parts; part++)
        {
            int at = other._last[part];
            if (at < 0)
            {
                continue;
            }

            int last = at + shift;
            while (at >= 0)
            {
                foreach (ref Entry entry in other.ChunkAt(at))
                {
                    entry.Group = map[entry.Group];
                }

                int before = other._before[at >> ChunkBits];
                _before[(at + shift) >> ChunkBits] = before < 0 ? _last[part] : before + shift;
                at = before;
            }

            _last[part] = last;
        }

        if (_slabCount + other._slabCount > _slabs.Length)
        {
            Array.Resize(ref _slabs, Math.Max(4, Math.Max(2 * _slabCount, _slabCount + other._slabCount)));
        }

        for (int slab = 0; slab < other._slabCount; slab++)
        {
            other._account.Hand(other._slabs[slab], _account);
            _slabs[_slabCount++] = other._slabs[slab];
        }

        _chunks = chunks;
        Count += other.Count;
        other._slabs = [];
        other._slabCount = 0;
        other._chunks = 0;
        other._last.Fill(-1);
        other.Count = 0;
    }

    /// <summary>
    /// The pairs handed to <paramref name="other"/>, group <c>g</c> as <c>map[g]</c> unless it is empty, and each value, an
    /// integer <c>v</c>, as <c>numbers[v]</c>: a slab at a time, given back once read. None is left here.
    /// </summary>
    internal void Drain(LaidPairs<TValue> other, ReadOnlySpan<int> map, ReadOnlySpan<int> numbers)
    {
        Unchain();
        KeyHash.PairSeeds seeds = KeyHash.Seeds;
        Span<int> last = other._last.AsSpan(0, Parts);
        for (int slab = 0; slab < _slabCount; slab++)
        {
            foreach (ref readonly Entry entry in Packed(slab))
            {
                int group = map.IsEmpty ? entry.Group : map[entry.Group];
                other.Lay(last, group, IntegerValues.Of<TValue>(numbers[(int)IntegerValues.AsLong(entry.Value)]), seeds);
            }

            _account.Return(_slabs[slab]);
            _slabs[slab] = default;
        }

        other.Count += Count;
        _slabCount = 0;
        Release();
    }

    /// <summary>
    /// The pairs of each slab in the order of their groups, where they lie, each held once there: what a walk of one group's
    /// reads (<see cref="From"/>). Nothing is taken for it, as what gives a lane's memory back to its query is written so. No
    /// pair is laid after, nor counted by parts.
    /// </summary>
    internal void Order()
    {
        if (_ordered)
        {
            return;
        }

        Unchain();
        _ordered = true;
        long count = 0;
        for (int slab = 0; slab < _slabCount; slab++)
        {
            Span<Entry> entries = Packed(slab);
            entries.Sort(default(ByGroup));
            int kept = Math.Min(1, entries.Length);
            for (int i = 1; i < entries.Length; i++)
            {
                if (entries[i].Group != entries[kept - 1].Group || !entries[i].Value.Equals(entries[kept - 1].Value))
                {
                    entries[kept++] = entries[i];
                }
            }

            // Where the slab's first chunks, read above, had theirs.
            _before[slab] = kept;
            count += kept;
        }

        Count = count;
    }

    /// <summary>The slabs, each in the order of its groups (<see cref="Order"/>).</summary>
    internal int Slabs => _slabCount;

    /// <summary>The pairs of <paramref name="slab"/> from the first of <paramref name="group"/>, or of the group that would follow it.</summary>
    internal ReadOnlySpan<Entry> From(int slab, int group)
    {
        ReadOnlySpan<Entry> entries = _slabs[slab].AsSpan(0, _before[slab]);
        int low = 0;
        int high = entries.Length;
        while (low < high)
        {
            int middle = (low + high) >> 1;
            if (entries[middle].Group < group)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return entries[low..];
    }

    /// <summary>Each chunk's pairs counted where the chunk before it was named, 0 for one that holds none: the parts are walked no more, but the slabs.</summary>
    private void Unchain()
    {
        if (_unchained)
        {
            return;
        }

        _unchained = true;
        for (int part = 0; part < Parts; part++)
        {
            int at = _last[part];
            while (at >= 0)
            {
                int before = _before[at >> ChunkBits];
                _before[at >> ChunkBits] = (at & (Chunk - 1)) + 1;
                at = before;
            }
        }
    }

    private void ThrowIfUnchained()
    {
        if (_unchained)
        {
            throw new InvalidOperationException("Pairs laid are read by parts before they are put in the order of their groups.");
        }
    }

    /// <summary>The pairs of <paramref name="slab"/> one after the other, from its start, its chunks closed up.</summary>
    private Span<Entry> Packed(int slab)
    {
        Span<Entry> entries = _slabs[slab].AsSpan(0, Slab);
        int held = 0;
        for (int chunk = slab * (Slab / Chunk); chunk < Math.Min(_chunks, (slab + 1) * (Slab / Chunk)); chunk++)
        {
            int count = _before[chunk];
            int start = (chunk * Chunk) & (Slab - 1);
            if (start > held)
            {
                entries.Slice(start, count).CopyTo(entries[held..]);
            }

            held += count;
        }

        return entries[..held];
    }

    /// <summary>The bytes of the slots and of the pairs of the table that makes those of <paramref name="part"/>, in every one of <paramref name="lanes"/>, distinct.</summary>
    private static long BytesOf(ReadOnlySpan<LaidPairs<TValue>> lanes, int part)
    {
        long laid = 0;
        foreach (LaidPairs<TValue> lane in lanes)
        {
            laid += lane.SizeOf(part);
        }

        return laid == 0 ? 0 : ((long)SlotsFor(laid) * sizeof(uint)) + (laid * Unsafe.SizeOf<Entry>());
    }

    /// <summary>The slots of a table of <paramref name="laid"/> pairs, twice as many were they all distinct: it never grows.</summary>
    private static int SlotsFor(long laid) => checked((int)BitOperations.RoundUpToPowerOf2((ulong)Math.Max(64, 2 * laid)));

    /// <summary>The pairs of <paramref name="part"/>, those met twice counted twice.</summary>
    private int SizeOf(int part)
    {
        ThrowIfUnchained();
        int size = 0;
        for (int at = _last[part]; at >= 0; at = _before[at >> ChunkBits])
        {
            size += (at & (Chunk - 1)) + 1;
        }

        return size;
    }

    /// <summary>The pairs of the chunk whose last is <paramref name="at"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<Entry> ChunkAt(int at) => _slabs[at >> SlabBits].AsSpan(at & (Slab - 1) & ~(Chunk - 1), (at & (Chunk - 1)) + 1);

    /// <summary>
    /// Whether the pairs are better held each once: the average part holds one pair <see cref="RowsPerPair"/> times or more, or
    /// values that many groups share leave one part <see cref="Fullest"/> times the average's. Asked again each time the pairs
    /// have doubled, for a hundredth of what laying them took; false in between.
    /// </summary>
    internal bool Repeats()
    {
        if (Count < _judged)
        {
            return false;
        }

        _judged = 2 * Count;
        long average = Count / Parts;
        int nearest = 0;
        long apart = long.MaxValue;
        for (int part = 0; part < Parts; part++)
        {
            long size = SizeOf(part);
            if (size > Fullest * Math.Max(average, Chunk))
            {
                return true;
            }

            if (Math.Abs(size - average) < apart)
            {
                apart = Math.Abs(size - average);
                nearest = part;
            }
        }

        // The nearest part holds twice the average's pairs at most, one part holding no more than the average: the same room in
        // every process, whose seeds draw the parts, so that a query's counted work does not hang on them.
        return (long)Distinct([this], maps: null, nearest, counts: default, _account, room: checked((int)(2 * average))) * RowsPerPair < SizeOf(nearest);
    }

    /// <summary>Every pair handed to <paramref name="table"/>, which counts each new one at its group in <paramref name="counts"/>.</summary>
    internal void Into(DistinctPairs<TValue> table, Span<long> counts)
    {
        ThrowIfUnchained();
        for (int part = 0; part < Parts; part++)
        {
            for (int at = _last[part]; at >= 0; at = _before[at >> ChunkBits])
            {
                foreach (ref readonly Entry entry in ChunkAt(at))
                {
                    if (table.Add(entry.Group, entry.Value))
                    {
                        counts[entry.Group]++;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Keeps the pairs of <paramref name="groups"/> alone, group <c>groups[i]</c> becoming group <c>i</c>, of
    /// <paramref name="count"/> groups there are.
    /// </summary>
    internal void Keep(ReadOnlySpan<int> groups, int count)
    {
        ThrowIfUnchained();
        Block<int> numbers = _account.Rent<int>(Math.Max(1, count), zeroed: false);
        numbers.Fill(-1);
        for (int i = 0; i < groups.Length; i++)
        {
            numbers[groups[i]] = i;
        }

        LaidPairs<TValue> kept = new LaidPairs<TValue>(_account);
        for (int part = 0; part < Parts; part++)
        {
            for (int at = _last[part]; at >= 0; at = _before[at >> ChunkBits])
            {
                foreach (ref readonly Entry entry in ChunkAt(at))
                {
                    int number = numbers[entry.Group];
                    if (number >= 0)
                    {
                        kept.Add(number, new ReadOnlySpan<TValue>(in entry.Value));
                    }
                }
            }
        }

        _account.Return(numbers);
        Release();
        (_slabs, _slabCount, _last, _before, _chunks, Count) = (kept._slabs, kept._slabCount, kept._last, kept._before, kept._chunks, kept.Count);
    }

    /// <summary>Gives the blocks back to their account: the pairs are let go, and read no more.</summary>
    internal void Release()
    {
        foreach (Block<Entry> slab in _slabs.AsSpan(0, _slabCount))
        {
            _account.Return(slab);
        }

        _account.Return(_last);
        _account.Return(_before);
        _slabs = [];
        _slabCount = 0;
        _last = default;
        _before = default;
        _chunks = 0;
        Count = 0;
    }

    /// <summary>
    /// The distinct pairs of <paramref name="part"/> in every one of <paramref name="lanes"/>, group <c>g</c> of
    /// <c>lanes[p]</c> read as <c>maps[p][g]</c>, or as itself with none: each new one counted at its group in
    /// <paramref name="counts"/>, unless it is empty, through a table that lives as long as the call, with room for
    /// <paramref name="room"/> pairs at least.
    /// </summary>
    /// <returns>The distinct pairs of the part.</returns>
    private static int Distinct(ReadOnlySpan<LaidPairs<TValue>> lanes, int[][]? maps, int part, Span<long> counts, TableArrays account, int room = 0)
    {
        long laid = 0;
        foreach (LaidPairs<TValue> lane in lanes)
        {
            laid += lane.SizeOf(part);
        }

        if (laid == 0)
        {
            return 0;
        }

        laid = Math.Max(laid, room);

        // A slot: the bits of the pair's hash below its home, over its number among those kept, plus one; 0 for none.
        int length = SlotsFor(laid);
        int bits = BitOperations.Log2((uint)length);
        uint mask = (uint)length - 1;
        Block<uint> slots = default;
        Block<Entry> kept = default;
        int count = 0;
        try
        {
            slots = account.Rent<uint>(length, zeroed: true);
            kept = account.Rent<Entry>((int)laid, zeroed: false);

            // A slot's number is masked by their length, and no more pairs are kept than are laid.
            ref uint first = ref slots.GetReference();
            ref Entry known = ref kept.GetReference();
            for (int p = 0; p < lanes.Length; p++)
            {
                LaidPairs<TValue> lane = lanes[p];
                ReadOnlySpan<int> map = maps is null ? default : maps[p];
                for (int at = lane._last[part]; at >= 0; at = lane._before[at >> ChunkBits])
                {
                    foreach (ref readonly Entry entry in lane.ChunkAt(at))
                    {
                        int group = maps is null ? entry.Group : map[entry.Group];
                        uint top = (uint)(DistinctPairs<TValue>.Spread(group, entry.Value) >> 32);
                        uint tag = top << bits;
                        uint slot = top >> (32 - bits);
                        while (true)
                        {
                            uint seen = Unsafe.Add(ref first, slot);
                            if (seen == 0)
                            {
                                Unsafe.Add(ref known, count) = new Entry { Value = entry.Value, Group = group };
                                Unsafe.Add(ref first, slot) = tag | (uint)++count;
                                if (!counts.IsEmpty)
                                {
                                    counts[group]++;
                                }

                                break;
                            }

                            if ((seen & ~mask) == tag)
                            {
                                ref readonly Entry same = ref Unsafe.Add(ref known, (seen & mask) - 1);
                                if (same.Group == group && same.Value.Equals(entry.Value))
                                {
                                    break;
                                }
                            }

                            slot = (slot + 1) & mask;
                        }
                    }
                }
            }

            return count;
        }
        finally
        {
            account.Return(slots);
            account.Return(kept);
        }
    }

    /// <summary>
    /// The distinct pairs of every lane counted by group into <paramref name="counts"/>, a part at a time on each lane of
    /// <paramref name="degree"/>. Group <c>g</c> of <c>all[p]</c> is group <c>maps[p][g]</c>, and value <c>v</c>, an integer,
    /// is value <c>numbers[p][v]</c> when <paramref name="numbers"/> is given. A lane that holds its pairs another way lays
    /// them first, and so does one whose values take new numbers, their parts with them. Every lane's pairs are let go here.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A part is counted once its query's turn came to take the bytes of its table, a hundredth of the pairs': the lanes' pairs
    /// are all in memory, which no part makes smaller, and one refused would fail the query for want of the last of them.
    /// </para>
    /// <para>
    /// A group's values are in every part, so that each worker counts in a block of its own, the workers' summed at the end;
    /// one worker alone counts where the slot keeps its counts.
    /// </para>
    /// </remarks>
    internal static async Task CountAsync(
        DistinctPairs<TValue>[] all, int[][]? numbers, int[][] maps, int groups, Execution.Spread degree, QueryMemory? memory, Block<long> counts,
        CancellationToken cancellationToken)
    {
        // A lane that lays its pairs gives back what held them as it goes, and is not refused in the middle.
        TableArrays tables = TableArrays.OfParts(memory);
        tables.Overdraws = true;
        LaidPairs<TValue>[] lanes = new LaidPairs<TValue>[all.Length];
        bool[] own = new bool[all.Length];
        ConcurrentBag<Block<long>> counted = [];
        try
        {
            await SideBySide.RunAsync(
                all.Length,
                p =>
                {
                    DistinctPairs<TValue> lane = all[p];
                    if (lane.Laid is { } laid && numbers is null)
                    {
                        lanes[p] = laid;
                        return;
                    }

                    own[p] = true;
                    LaidPairs<TValue> into = lanes[p] = new LaidPairs<TValue>(tables);
                    if (lane.Laid is { } renumbered)
                    {
                        renumbered.Drain(into, map: default, numbers![p]);
                        lane.Release();
                        return;
                    }

                    DistinctPairs<TValue>.Walk walk = lane.All();
                    while (walk.Next(out int group, out TValue value))
                    {
                        TValue number = numbers is null ? value : IntegerValues.Of<TValue>(numbers[p][(int)IntegerValues.AsLong(value)]);
                        into.Add(group, new ReadOnlySpan<TValue>(in number));
                    }

                    lane.Release();
                },
                degree,
                cancellationToken).ConfigureAwait(false);
            counts.AsSpan(0, groups).Clear();
            await PairedParts.InTurnAsync(
                Parts,
                part => BytesOf(lanes, part),
                part =>
                {
                    if (degree.Degree <= 1)
                    {
                        Distinct(lanes, maps, part, counts.AsSpan(0, groups), TableArrays.Uncounted);
                        return;
                    }

                    if (!counted.TryTake(out Block<long> count))
                    {
                        count = tables.Rent<long>(groups, zeroed: true);
                    }

                    try
                    {
                        Distinct(lanes, maps, part, count.AsSpan(0, groups), TableArrays.Uncounted);
                    }
                    finally
                    {
                        counted.Add(count);
                    }
                },
                degree,
                memory,
                cancellationToken).ConfigureAwait(false);
            foreach (Block<long> count in counted)
            {
                for (int group = 0; group < groups; group++)
                {
                    counts[group] += count[group];
                }
            }
        }
        finally
        {
            foreach (Block<long> count in counted)
            {
                tables.Return(count);
            }

            for (int p = 0; p < lanes.Length; p++)
            {
                if (own[p])
                {
                    lanes[p]?.Release();
                }
            }
        }
    }

    /// <summary>A value and the group that saw it, as close together as their bytes let them.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = sizeof(int))]
    internal struct Entry
    {
        public TValue Value;
        public int Group;
    }

    /// <summary>The pairs by their groups, those of one group by the words of their values: a pair met twice follows itself.</summary>
    private readonly struct ByGroup : IComparer<Entry>
    {
        public int Compare(Entry x, Entry y)
        {
            if (x.Group != y.Group)
            {
                return x.Group < y.Group ? -1 : 1;
            }

            (ulong low, ulong high) = KeyWords.Of(x.Value);
            (ulong otherLow, ulong otherHigh) = KeyWords.Of(y.Value);
            int order = high.CompareTo(otherHigh);
            return order != 0 ? order : low.CompareTo(otherLow);
        }
    }
}
