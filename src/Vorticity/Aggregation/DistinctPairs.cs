using System;
using System.Runtime.CompilerServices;
using Vorticity.Buffers;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The (group, value) pairs of a distinct count of fixed-width values, each once: as a bit each while they are integers so
/// close together that their bits weigh less than the pairs (<see cref="DistinctBits"/>), or else the pairs in the order
/// they came, found by an open-addressing table of their numbers, each
/// chained to the pair its group met before. A group's pairs are read without reading another's: a
/// merge of some groups, a part of a parallel merge, reads theirs alone, where a set of pairs read
/// every pair of every group for each part; keeping a few groups, as a streaming group by does, reads
/// their pairs alone and holds no other, in arrays of the size the most pairs held at once took.
/// </summary>
/// <remarks>
/// <para>
/// A pair takes its value, its group and the number of its group's pair before it, and a slot of
/// four bytes at most half full: 24 bytes for a <see cref="long"/>, where a set's entry and bucket
/// took 28. The slots probe linearly, under <see cref="DistinctEntry{TValue}.Hash"/>, whose seeds no
/// column can aim at.
/// </para>
/// <para>
/// Which of the two holds the pairs is judged on what they are: a table, made bits when it is about to double and would
/// weigh more than they; bits, made a table when they are asked to cover more than its pairs would take.
/// </para>
/// <para>
/// Pairs nearly all new, more of them than a private cache holds, are neither while their rows come: laid as they came
/// (<see cref="LaidPairs{TValue}"/>, <see cref="TryLay"/>), they are counted once the last is read, or made a table
/// (<see cref="Settle"/>) by whatever reads them before.
/// </para>
/// </remarks>
internal sealed class DistinctPairs<TValue>
    where TValue : unmanaged, IEquatable<TValue>
{
    // The bits that hold the pairs; null when the table below does.
    private DistinctBits? _bits;

    // The pairs as their rows gave them, counted at no group yet; null when the table below holds them, or the bits.
    private LaidPairs<TValue>? _laid;

    // Whether bits may hold them: a table of its own caller's, which reads the pairs by their numbers, says no.
    private readonly bool _packs;

    // The groups there are.
    private int _groups;

    // The first blocks made at their size, as a table's first arrays were: given back, they join the pool; a table never
    // released leaves them to the collector, never taking the pool's for good.
    private Block<Pair> _pairs = Blocks.Allocate<Pair>(FirstPairs);

    // A pair's number plus one, read only where its slot's tag agrees: a power of two of them, at most half full.
    private Block<int> _slots = Blocks.Allocate<int>(2 * FirstPairs);

    // Each slot's tag, 0 for none: its top bit set over the top seven bits of the pair's hash, read
    // first, so that a new pair finds its free slot without reading the pairs its chain passes.
    private Block<byte> _tags = Blocks.Allocate<byte>(2 * FirstPairs);

    // Each group's last pair, its number plus one, 0 for a group with none.
    private Block<int> _first;

    private int _count;

    // The pairs bits may weigh as much as, whatever those met: twice those the first rows foretold (Foretell); 0 before.
    private long _foretold;

    // The blocks the last Keep moved the pairs out of, which the next moves them into (Keep).
    private Block<Pair> _sparePairs;
    private Block<int> _spareSlots;
    private Block<byte> _spareTags;
    private Block<int> _spareFirst;

    // The account its blocks grow under, the query's memory's.
    private TableArrays _account = TableArrays.Uncounted;

    /// <summary>The pairs a new table takes before it doubles.</summary>
    private const int FirstPairs = 16;

    /// <summary>No pair yet. They never become bits when <paramref name="packs"/> is false, for a caller that reads them by their numbers.</summary>
    internal DistinctPairs(bool packs = true) => _packs = packs && IntegerValues.Are<TValue>();

    /// <summary>Whether bits hold the pairs, which then have no numbers (<see cref="Unpack()"/>).</summary>
    internal DistinctBits? Bits => _bits;

    /// <summary>The pairs laid as their rows gave them (<see cref="TryLay"/>), which no count tells yet; null when each is held once.</summary>
    internal LaidPairs<TValue>? Laid => _laid;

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
        _foretold = 0;
        _bits?.Release();
        _bits = null;
        _laid?.Release();
        _laid = null;
    }

    /// <summary>
    /// Makes bits of the pairs that <paramref name="rows"/> rows gave, when those that <paramref name="expected"/> rows will
    /// give, as a uniform column's would (<see cref="AggregationPartition.ForetoldValues"/>), in
    /// <paramref name="groups"/> groups, are to weigh half of what those bits do at least, and <paramref name="memory"/>
    /// grants the bits on each of <paramref name="lanes"/> lanes.
    /// </summary>
    /// <remarks>
    /// Judged on the pairs met alone, a table gave way to bits once it weighed as much: a count of a million users by a
    /// hundred values placed half a million pairs by their hashes first, and on four lanes every one of each lane's.
    /// </remarks>
    internal void Foretell(long rows, long expected, long groups, QueryMemory? memory, int lanes)
    {
        if (!_packs || _bits is not null || _laid is not null || _count == 0 || groups > int.MaxValue)
        {
            return;
        }

        long pairs = AggregationPartition.ForetoldValues(rows, _count, expected);
        (long least, long most) = Extremes();
        long bytes = DistinctBits.BytesFor((int)Math.Max(groups, _groups), least, most);
        if (bytes > BytesOf(2 * pairs) || (memory is not null && !memory.CanGrow(bytes * lanes)))
        {
            return;
        }

        _foretold = 2 * pairs;
        if (!Pack())
        {
            _foretold = 0;
        }
    }

    /// <summary>The pairs foretold from which they are laid: those whose table no private cache holds.</summary>
    private const long LaidFrom = 1 << 17;

    /// <summary>The pairs foretold for each group at least for lanes to lay them: the groups' keys are then merged in series.</summary>
    private const int PairsPerGroup = 16;

    /// <summary>The pairs a lane lays at most, half those an <see cref="int"/> numbers: past them they are held each once.</summary>
    private const long MostLaid = 1 << 30;

    /// <summary>
    /// Lays the pairs that <paramref name="rows"/> rows gave, and those of the rows to come, when what those
    /// <paramref name="expected"/> rows will give, as a uniform column's would, is a pair for every
    /// <see cref="LaidPairs{TValue}.RowsPerPair"/> rows at least and more than a cache holds, and <paramref name="memory"/>
    /// grants the rows twice, laid then made distinct, on each of <paramref name="lanes"/> lanes, whose groups are then few
    /// for their pairs. The counts of the pairs met, in <paramref name="counts"/>, go back to zero: nothing reads them before
    /// the pairs are counted (<see cref="PairedParts.CountAsync"/>) or made a table (<see cref="Settle"/>).
    /// </summary>
    internal void TryLay(long rows, long expected, long groups, QueryMemory? memory, int lanes, Span<long> counts)
    {
        if (_bits is not null || _laid is not null || _count == 0)
        {
            return;
        }

        long pairs = AggregationPartition.ForetoldValues(rows, _count, expected);
        if (pairs < LaidFrom || expected > Math.Min(MostLaid, LaidPairs<TValue>.RowsPerPair * pairs) || (lanes > 1 && groups > pairs / PairsPerGroup)
            || (memory is not null && !memory.CanGrow(2 * LaidPairs<TValue>.BytesOf(expected) * lanes)))
        {
            return;
        }

        LaidPairs<TValue> laid = new LaidPairs<TValue>(_account);
        foreach (ref readonly Pair pair in _pairs.AsSpan(0, _count))
        {
            laid.Add(pair.Group, new ReadOnlySpan<TValue>(in pair.Value));
        }

        if (laid.Repeats())
        {
            laid.Release();
            return;
        }

        LetGoTable();
        counts.Clear();
        _laid = laid;
    }

    /// <summary>
    /// The pairs laid made a table of them, each new one counted at its group in <paramref name="counts"/>; nothing for pairs
    /// held each once. Taken past the query's budget where it does not hold it, as <see cref="Unpack()"/> takes its own.
    /// </summary>
    internal void Settle(Span<long> counts)
    {
        if (_laid is not { } laid)
        {
            return;
        }

        _laid = null;
        MakeTable(checked((int)laid.Count));
        laid.Into(this, counts);
        laid.Release();
    }

    /// <summary>
    /// Every pair of <paramref name="source"/>, whose group <c>g</c> is group <c>map[g]</c> here, merged into these when either
    /// holds them laid: laid here from then on, with those these held, <paramref name="counts"/> back to zero as
    /// <see cref="TryLay"/> leaves them. False, and nothing merged, when neither does. The slabs <paramref name="source"/> laid
    /// change hands, or are given back as they are read when its values take <paramref name="numbers"/>: a table of each was
    /// made first, past the budget, where merging is to give memory back.
    /// </summary>
    internal bool TryMergeLaid(DistinctPairs<TValue> source, ReadOnlySpan<int> map, ReadOnlySpan<int> numbers, Span<long> counts)
    {
        if (_laid is null && source._laid is null)
        {
            return false;
        }

        if (_laid is not { } laid)
        {
            laid = new LaidPairs<TValue>(_account);
            Walk own = All();
            while (own.Next(out int group, out TValue value))
            {
                laid.Add(group, new ReadOnlySpan<TValue>(in value));
            }

            LetGoTable();
            _bits?.Release();
            _bits = null;
            counts.Clear();
            _laid = laid;
        }

        if (source._laid is { } theirs)
        {
            if (numbers.IsEmpty)
            {
                laid.Take(theirs, map);
            }
            else
            {
                theirs.Drain(laid, map, numbers);
            }

            return true;
        }

        Walk walk = source.All();
        while (walk.Next(out int group, out TValue value))
        {
            TValue number = numbers.IsEmpty ? value : IntegerValues.Of<TValue>(numbers[(int)IntegerValues.AsLong(value)]);
            laid.Add(map[group], new ReadOnlySpan<TValue>(in number));
        }

        return true;
    }

    /// <summary>
    /// Makes the pairs ready to be walked group by group (<see cref="Of"/>) once every one is met, with nothing taken: those
    /// laid put in the order of their groups where they lie, a pair met twice in two of their slabs walked twice.
    /// </summary>
    internal void Order() => _laid?.Order();

    /// <summary>The pairs held; those laid, each as many times as rows gave it.</summary>
    internal long Count => _laid?.Count ?? _bits?.Count ?? _count;

    /// <summary>
    /// The bytes the pairs, of <paramref name="groups"/> new groups at most, would take more were <paramref name="more"/> new
    /// ones to come, of values from <paramref name="least"/> to <paramref name="most"/>: the bits' new block, when those are
    /// given or bits hold the pairs, a value past their span not foreseen when they are not; or the table's.
    /// </summary>
    internal long GrowthFor(int groups, int more, long least = long.MaxValue, long most = long.MinValue)
    {
        if (_laid is { } laid)
        {
            return laid.GrowthFor(more);
        }

        if (_bits is not null || (_packs && _count == 0 && least <= most))
        {
            DistinctBits bits = _bits ?? new DistinctBits(_account);
            long bytes = bits.GrowthFor((int)Math.Min((long)_groups + groups, int.MaxValue), least, most);
            return bytes <= BytesOf(Math.Max(Math.Max(bits.Count, _foretold), more)) ? bytes : BytesOf(bits.Count + more);
        }

        return GrowthFor(more);
    }

    /// <summary>The bytes the table's pairs and their slots, at most half full, would take more were <paramref name="more"/> new pairs to come.</summary>
    private long GrowthFor(int more) =>
        TableGrowth.Of(_count, more, _pairs.Length, _pairs.Length, Unsafe.SizeOf<Pair>()) + TableGrowth.Of(_count, more, _tags.Length, _tags.Length / 2, sizeof(byte) + sizeof(int));

    /// <summary>The bytes of the pairs, the slots and the groups' chains, at their capacity, and of the arrays kept for the next <see cref="Keep"/>; or the bits'.</summary>
    internal long Footprint =>
        (_bits?.Footprint ?? 0) + (_laid?.Footprint ?? 0)
        + ((long)(_pairs.Length + _sparePairs.Length) * Unsafe.SizeOf<Pair>())
        + ((long)(_slots.Length + _first.Length + _spareSlots.Length + _spareFirst.Length) * sizeof(int))
        + _tags.Length + _spareTags.Length;

    /// <summary>Tells the pairs there are <paramref name="groups"/> groups at least from now on.</summary>
    internal void EnsureGroups(int groups) => _groups = Math.Max(_groups, groups);

    /// <summary>Makes room for the chain of every group.</summary>
    private void EnsureChains()
    {
        if (_groups > _first.Length)
        {
            TableArrays.Resize(_account, ref _first, Scratch.Capacity(_groups, _first.Length));
        }
    }

    /// <summary>
    /// Adds the pair (<paramref name="group"/>, <paramref name="value"/>), of a group there is (<see cref="EnsureGroups"/>);
    /// whether it was new, false for a pair laid, which is counted later.
    /// </summary>
    internal bool Add(int group, TValue value)
    {
        if (_laid is { } laid)
        {
            laid.Add(group, new ReadOnlySpan<TValue>(in value));
            return false;
        }

        if (_bits is { } bits)
        {
            long at = IntegerValues.AsLong(value);
            if (Covers(at, at, bits.Count))
            {
                return bits.Add(group, at);
            }
        }

        EnsureChains();
        return Add(group, value, chained: true);
    }

    /// <summary>
    /// Adds the pairs (<c>groups[i]</c>, <c>values[i]</c>), each new one counted at its group in <paramref name="counts"/>.
    /// </summary>
    internal void AddMany(ReadOnlySpan<int> groups, ReadOnlySpan<TValue> values, Span<long> counts)
    {
        values = values[..groups.Length];
        if (_laid is { } laid)
        {
            laid.Add(groups, values);
            Judge(laid, counts);
            return;
        }

        if (Takes(values))
        {
            _bits!.Add(groups, values, counts);
            return;
        }

        EnsureChains();
        for (int i = 0; i < groups.Length; i++)
        {
            if (Add(groups[i], values[i], chained: true))
            {
                counts[groups[i]]++;
            }

            if (_bits is not null)
            {
                // The table was about to double, and the pairs are bits now: the rest of the rows go there.
                AddMany(groups[(i + 1)..], values[(i + 1)..], counts);
                return;
            }
        }
    }

    /// <summary>Adds <paramref name="values"/> to <paramref name="group"/>, those that were new counted there in <paramref name="counts"/>.</summary>
    internal void AddMany(int group, ReadOnlySpan<TValue> values, Span<long> counts)
    {
        if (_laid is { } laid)
        {
            laid.Add(group, values);
            Judge(laid, counts);
            return;
        }

        if (Takes(values))
        {
            counts[group] += _bits!.Add(group, values);
            return;
        }

        EnsureChains();
        for (int i = 0; i < values.Length; i++)
        {
            counts[group] += Add(group, values[i], chained: true) ? 1 : 0;
            if (_bits is not null)
            {
                AddMany(group, values[(i + 1)..], counts);
                return;
            }
        }
    }

    /// <summary>The pairs laid made a table when they repeat after all (<see cref="LaidPairs{TValue}.Repeats"/>), or are too many to lay.</summary>
    private void Judge(LaidPairs<TValue> laid, Span<long> counts)
    {
        if (laid.Count >= MostLaid || laid.Repeats())
        {
            Settle(counts);
        }
    }

    /// <summary>Whether bits hold the pairs and cover <paramref name="values"/>, which come next; bits that may not are made pairs.</summary>
    private bool Takes(ReadOnlySpan<TValue> values)
    {
        if (_bits is not { } bits)
        {
            return false;
        }

        if (values.IsEmpty)
        {
            return true;
        }

        (long least, long most) = IntegerValues.Extremes(values);
        return Covers(least, most, bits.Count);
    }

    /// <summary>
    /// Whether bits hold the pairs, there being none in the table, and cover the values from <paramref name="least"/> to
    /// <paramref name="most"/>, in the bytes a table of <paramref name="pairs"/> pairs takes; bits that may not are made pairs.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Covers(long least, long most, long pairs)
    {
        DistinctBits bits = _bits ?? new DistinctBits(_account);
        if (bits.TryCover(_groups, least, most, BytesOf(Math.Max(pairs, _foretold))))
        {
            _bits = bits;
            return true;
        }

        Unpack();
        return false;
    }

    /// <summary>The bytes of a table of <paramref name="pairs"/> pairs: what as many pairs held as bits may weigh.</summary>
    internal static long BytesOf(long pairs) =>
        (long)Math.Min(long.MaxValue >> 8, System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)Math.Max(pairs, 1)))
        * (Unsafe.SizeOf<Pair>() + (2 * (sizeof(int) + sizeof(byte))));

    /// <summary>The least and the greatest value of the pairs, integers; the greatest and the least integer when there is none.</summary>
    internal (long Least, long Most) Extremes()
    {
        if (_bits is { } bits)
        {
            return (bits.Least, bits.Most);
        }

        long least = long.MaxValue;
        long most = long.MinValue;
        foreach (ref readonly Pair pair in _pairs.AsSpan(0, _count))
        {
            long value = IntegerValues.AsLong(pair.Value);
            least = Math.Min(least, value);
            most = Math.Max(most, value);
        }

        return (least, most);
    }

    /// <summary>
    /// The pairs of a table about to double made bits, when those weigh less than the table would; whether they were. The
    /// table's blocks are given back.
    /// </summary>
    private bool Pack()
    {
        if (!_packs || _groups == 0)
        {
            return false;
        }

        ReadOnlySpan<Pair> pairs = _pairs.AsSpan(0, _count);
        (long least, long most) = Extremes();
        DistinctBits bits = new DistinctBits(_account);
        if (!bits.TryCover(_groups, least, most, BytesOf(Math.Max(_count, _foretold))))
        {
            return false;
        }

        foreach (ref readonly Pair pair in pairs)
        {
            bits.Add(pair.Group, IntegerValues.AsLong(pair.Value));
        }

        LetGoTable();
        _bits = bits;
        return true;
    }

    /// <summary>The table's blocks given back, the bits or the pairs laid holding its pairs.</summary>
    private void LetGoTable()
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

    /// <summary>The blocks of a table of <paramref name="count"/> pairs, none in it yet, taken past the query's budget where it does not hold them.</summary>
    private void MakeTable(int count)
    {
        int length = Math.Max(2 * FirstPairs, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((2 * (uint)count) + 1));
        _pairs = _account.Rent<Pair>(length / 2, zeroed: false, overdraw: true);
        _slots = _account.Rent<int>(length, zeroed: false, overdraw: true);
        _tags = _account.Rent<byte>(length, zeroed: true, overdraw: true);
        _first = _account.Rent<int>(Scratch.Capacity(Math.Max(1, _groups), 0), zeroed: true, overdraw: true);
    }

    /// <summary>
    /// The pairs as a table of them (<see cref="Unpack()"/>), each integer value <c>v</c> become <c>numbers[v]</c> when
    /// <paramref name="numbers"/> is given: read by their numbers from then on, found by none of their slots.
    /// </summary>
    internal void Unpack(ReadOnlySpan<int> numbers)
    {
        Unpack();
        if (numbers.IsEmpty)
        {
            return;
        }

        foreach (ref Pair pair in _pairs.AsSpan(0, _count))
        {
            pair.Value = IntegerValues.Of<TValue>(numbers[(int)IntegerValues.AsLong(pair.Value)]);
        }
    }

    /// <summary>
    /// The pairs held as bits made a table of them, numbered in the order of their groups and values; nothing for pairs that
    /// are one. The table is taken past the query's budget where it does not hold it: its lane, which then goes to the
    /// scratch or the core at the next batch, asked for none of it before this one.
    /// </summary>
    internal void Unpack()
    {
        if (_bits is not { } bits)
        {
            return;
        }

        MakeTable(checked((int)bits.Count));
        Walk walk = All();
        _bits = null;
        while (walk.Next(out int group, out TValue value))
        {
            Add(group, value, chained: true);
        }

        bits.Release();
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
        if (_count * 2 > tags.Length && !(chained && Pack()))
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
    internal static ulong Spread(int group, TValue value) => DistinctEntry<TValue>.Hash(group, value) * Spreading;

    /// <summary>A slot's tag: its top bit, so that none is zero, over the seven bits of the product below the home's.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Tag(ulong spread, int shift) => (byte)(0x80 | (spread >> (shift - 7)));

    /// <summary>Adds every pair of <paramref name="other"/>, its group <c>g</c> as <c>map[g]</c>, in the order they lie; each new one counted at its group.</summary>
    internal void MergeAll(DistinctPairs<TValue> other, ReadOnlySpan<int> map, Span<long> counts)
    {
        if (Joins(other))
        {
            for (int group = 0; group < map.Length; group++)
            {
                counts[map[group]] += _bits!.AddRow(other._bits!, group, map[group]);
            }

            return;
        }

        Walk walk = other.All();
        while (walk.Next(out int from, out TValue value))
        {
            int group = map[from];
            if (Add(group, value))
            {
                counts[group]++;
            }
        }
    }

    /// <summary>Adds the pairs of group <paramref name="from"/> of <paramref name="other"/> as group <paramref name="into"/>, its own alone read.</summary>
    /// <returns>The pairs that were new.</returns>
    internal long MergeGroup(DistinctPairs<TValue> other, int from, int into)
    {
        if (Joins(other))
        {
            return _bits!.AddRow(other._bits!, from, into);
        }

        long added = 0;
        Walk walk = other.Of(from);
        while (walk.Next(out _, out TValue value))
        {
            added += Add(into, value) ? 1 : 0;
        }

        return added;
    }

    /// <summary>Whether bits hold the pairs of both, these ones covering every value of <paramref name="other"/>'s.</summary>
    private bool Joins(DistinctPairs<TValue> other)
    {
        if (!_packs || other._bits is not { Count: > 0 } theirs || (_bits is null && _count > 0))
        {
            return false;
        }

        return Covers(theirs.Least, theirs.Most, Math.Max(Count, theirs.Count));
    }

    /// <summary>Adds the values of group <paramref name="from"/> to <paramref name="set"/>, its own alone read; the values that were new.</summary>
    internal long AddTo(DistinctValues<TValue> set, int from)
    {
        long added = 0;
        Walk walk = Of(from);
        while (walk.Next(out _, out TValue value))
        {
            added += set.Add(value) ? 1 : 0;
        }

        return added;
    }

    /// <summary>Writes the values of group <paramref name="group"/> that <paramref name="share"/> keeps, its own alone read; the values written.</summary>
    internal int WriteGroup(int group, SpillBuffer buffer, PairPass share)
    {
        int written = 0;
        Walk walk = Of(group);
        while (walk.Next(out _, out TValue value))
        {
            if (share.Whole || share.Keeps(PairPass.Of(value)))
            {
                buffer.Write(value);
                written++;
            }
        }

        return written;
    }

    /// <summary>Every pair, in the order they lie.</summary>
    internal Walk All() => new Walk(this, -1);

    /// <summary>The pairs of <paramref name="group"/> alone; none for a group with none.</summary>
    internal Walk Of(int group) => new Walk(this, group);

    /// <summary>
    /// A walk over the pairs, or over a group's (<see cref="All"/>, <see cref="Of"/>): the table's in the order they came,
    /// or a group's last first; those held as bits by their groups, then their values. No pair is added meanwhile.
    /// </summary>
    internal ref struct Walk
    {
        private readonly ReadOnlySpan<Pair> _pairs;
        private readonly bool _chain;

        // The words of pairs held as bits, the value of a row's first bit, the shift of a word's index to its row, and the
        // group of a walk of one.
        private readonly bool _bits;
        private readonly ReadOnlySpan<ulong> _words;
        private readonly long _low;
        private readonly int _shift;
        private readonly int _group;

        // What is left of the word read last, and its index, or a pair's number.
        private ulong _word;
        private int _at;

        // Pairs laid, in the order of their groups (Order): the slab read, and what is left of it from the group's on.
        private readonly LaidPairs<TValue>? _laid;
        private int _slab;
        private ReadOnlySpan<LaidPairs<TValue>.Entry> _rest;

        internal Walk(DistinctPairs<TValue> of, int group)
        {
            _chain = group >= 0;
            if (of._laid is { } laid)
            {
                _laid = _chain ? laid : throw new InvalidOperationException("Pairs laid as their rows gave them are walked group by group, or once they are made a table.");
                _group = group;
                _slab = -1;
                return;
            }

            if (of._bits is { } bits)
            {
                _bits = true;
                _words = _chain ? bits.Row(group) : bits.Words;
                _low = bits.Low;
                _shift = System.Numerics.BitOperations.Log2((uint)bits.Stride);
                _group = Math.Max(group, 0);
                _at = -1;
                return;
            }

            _pairs = of._pairs.AsSpan(0, of._count);
            _at = !_chain ? 0 : group < of._first.Length ? of._first[group] - 1 : -1;
        }

        /// <summary>The next pair; false past the last.</summary>
        internal bool Next(out int group, out TValue value)
        {
            if (_bits)
            {
                return NextBit(out group, out value);
            }

            if ((uint)_at >= (uint)_pairs.Length)
            {
                if (_laid is not null)
                {
                    return NextLaid(_laid, out group, out value);
                }

                group = 0;
                value = default;
                return false;
            }

            ref readonly Pair pair = ref _pairs[_at];
            group = pair.Group;
            value = pair.Value;
            _at = _chain ? pair.Next - 1 : _at + 1;
            return true;
        }

        private bool NextLaid(LaidPairs<TValue> laid, out int group, out TValue value)
        {
            group = _group;
            while (_rest.IsEmpty || _rest[0].Group != _group)
            {
                if (++_slab >= laid.Slabs)
                {
                    _rest = default;
                    value = default;
                    return false;
                }

                _rest = laid.From(_slab, _group);
            }

            value = _rest[0].Value;
            _rest = _rest[1..];
            return true;
        }

        private bool NextBit(out int group, out TValue value)
        {
            while (_word == 0)
            {
                if (++_at >= _words.Length)
                {
                    group = 0;
                    value = default;
                    return false;
                }

                _word = _words[_at];
            }

            int bit = System.Numerics.BitOperations.TrailingZeroCount(_word);
            _word &= _word - 1;
            group = _chain ? _group : _at >> _shift;
            value = IntegerValues.Of<TValue>(_low + ((long)(_at & ((1 << _shift) - 1)) << 6) + bit);
            return true;
        }
    }

    /// <summary>The group of pair <paramref name="number"/> of a table of them (<see cref="Unpack()"/>).</summary>
    internal int GroupAt(int number) => _pairs[number].Group;

    /// <summary>The value of pair <paramref name="number"/> of a table of them (<see cref="Unpack()"/>).</summary>
    internal TValue ValueAt(int number) => _pairs[number].Value;

    /// <summary>
    /// Every integer value <c>v</c> held become <c>numbers[v]</c>, its pair found again: numbers of values kept of others,
    /// each lesser than or equal to the one it had, no two alike.
    /// </summary>
    internal void Renumber(ReadOnlySpan<int> numbers)
    {
        if (_bits is { Low: 0 } bits)
        {
            ScratchBlock<ulong> row = default;
            Scratch.Grow(ref row, bits.Stride);
            bits.Renumber(numbers, row.AsSpan(0, bits.Stride));
            Scratch.Return(ref row);
            return;
        }

        Unpack(numbers);
        Rehash(_tags.Length);
    }

    /// <summary>
    /// Each pair's part, into <paramref name="partOf"/>, of <see cref="Count"/> entries: the top bits past
    /// <paramref name="shift"/> of its hash under its group's target <c>map[g]</c>, so that the same pair in every lane falls
    /// in one part; or, with <paramref name="byGroup"/>, of its group's target alone, every pair of a group from every lane
    /// in one part, which owns the group (<see cref="PairedParts.CutAsync"/>).
    /// </summary>
    /// <returns>Where each part's pairs start once placed, then the end.</returns>
    internal int[] PartsOf(ReadOnlySpan<int> map, int shift, int parts, bool byGroup, Span<int> partOf)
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
        _groups = 0;
        if (_laid is not null)
        {
            // What was laid is let go: the rows to come are held each once, in a table of their own.
            _laid.Release();
            _laid = null;
            MakeTable(0);
            return;
        }

        if (_bits is { } bits)
        {
            bits.Clear();
            return;
        }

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
        int there = _groups;
        _groups = groups.Length;
        if (_laid is { } laid)
        {
            laid.Keep(groups, there);
            return;
        }

        if (_bits is { } bits)
        {
            bits.Keep(groups);
            return;
        }

        Block<Pair> pairs = _pairs;
        Block<int> first = _first;
        int kept = 0;
        foreach (int group in groups)
        {
            for (int number = group < first.Length ? first[group] : 0; number != 0; number = pairs[number - 1].Next)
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
            for (int number = groups[i] < first.Length ? first[groups[i]] : 0; number != 0; number = pairs[number - 1].Next)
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
