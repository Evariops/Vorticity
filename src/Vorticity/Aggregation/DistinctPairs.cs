using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Buffers;
using Vorticity.Paging;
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
/// It grows before a pair goes in, never after: refused room (<see cref="NoRoomException"/>), it holds the pairs it held, and
/// the same rows come again.
/// </para>
/// </remarks>
internal sealed class DistinctPairs<TValue>
    where TValue : unmanaged, IEquatable<TValue>
{
    // The bits that hold the pairs; null when the table below does.
    private DistinctBits? _bits;

    // The groups there are.
    private int _groups;

    // No block before the first pair: a table of none takes nothing.
    private Block<Pair> _pairs;

    // A pair's number plus one, read only where its slot's tag agrees: a power of two of them, at most half full.
    private Block<int> _slots;

    // Each slot's tag, 0 for none: its top bit set over the top seven bits of the pair's hash, read
    // first, so that a new pair finds its free slot without reading the pairs its chain passes.
    private Block<byte> _tags;

    // Each group's last pair, its number plus one, 0 for a group with none.
    private Block<int> _first;

    private int _count;

    // The account its blocks grow under, the query's memory's.
    private TableArrays _account = TableArrays.Uncounted;

    // The pairs laid by part instead, once most rows bring a new one and whoever holds the pairs may (MayLay).
    private LaidPairs<TValue>? _laid;
    private Func<bool>? _takes;

    // The rows added, those there were when it was last judged whether to lay, with the pairs held then, and the pairs at which
    // it is judged again; or at which pairs laid are looked at for repeats.
    private long _rows;
    private long _rowsJudged;
    private long _pairsJudged;
    private long _judgeAt = LaidFrom;

    /// <summary>The pairs a table holds, past a private cache, from which they may be laid by part.</summary>
    private const int LaidFrom = 1 << 16;

    /// <summary>The pairs laid from which they are looked at for repeats.</summary>
    private const int RepeatsFrom = 1 << 20;

    /// <summary>The pairs a group has at least, on the mean, for them to be laid: a share of the values is counted over every group.</summary>
    private const int PairsPerGroup = 16;

    /// <summary>The pairs laid by part; null for a table, or bits.</summary>
    internal LaidPairs<TValue>? Laid => _laid;

    /// <summary>The pairs may be laid by part, when <paramref name="takes"/> says so as they are about to.</summary>
    internal void MayLay(Func<bool>? takes) => _takes = takes;

    /// <summary>
    /// The pairs of a table, or of bits, laid by part of their values' hash; or of <paramref name="parts"/>, by value, a text's
    /// number. The counts of groups are no more: the caller forgets them.
    /// </summary>
    /// <exception cref="NoRoomException">There is no room for them beside the table: nothing changed.</exception>
    internal void Lay(ReadOnlySpan<byte> parts)
    {
        LaidPairs<TValue> laid = new LaidPairs<TValue>(_account);
        try
        {
            Span<int> groups = stackalloc int[Gathered];
            Span<TValue> values = stackalloc TValue[Gathered];
            Walk walk = All();
            for (bool more = true; more;)
            {
                int count = 0;
                while (count < Gathered && (more = walk.Next(out groups[count], out values[count])))
                {
                    count++;
                }

                Lay(laid, groups[..count], values[..count], parts);
            }
        }
        catch (NoRoomException)
        {
            laid.Release();
            throw;
        }

        LetGoTable();
        _bits?.Release();
        _bits = null;
        _laid = laid;
        _judgeAt = Math.Max(RepeatsFrom, 2 * laid.Count);
    }

    /// <summary>The pairs gathered to be laid together.</summary>
    private const int Gathered = 256;

    private static void Lay(LaidPairs<TValue> laid, ReadOnlySpan<int> groups, ReadOnlySpan<TValue> values, ReadOnlySpan<byte> parts)
    {
        if (parts.IsEmpty)
        {
            laid.Add(groups, values);
            return;
        }

        laid.Add(groups, MemoryMarshal.Cast<TValue, int>(values), parts);
    }

    /// <summary>
    /// Whether the pairs to come are laid by part, those held too: most of the last rows brought a new one to a table past a
    /// private cache, of few groups. The counts of the groups are then to be forgotten.
    /// </summary>
    internal bool TurnsToLay()
    {
        if (_takes is null || _laid is not null || Count < _judgeAt)
        {
            return false;
        }

        long rows = _rows - _rowsJudged;
        bool isNew = (Count - _pairsJudged) * 2 >= rows;
        (_rowsJudged, _pairsJudged, _judgeAt) = (_rows, Count, 2 * Count);
        return isNew && Count / Math.Max(1, _groups) >= PairsPerGroup && _account.TryAhead(LaidPairs<TValue>.BytesOf(Count)) && _takes();
    }

    /// <summary>
    /// Whether pairs laid come back too often to stay so: they are a table again, each counted at its group in
    /// <paramref name="counts"/>. Refused the room for the table, they stay laid.
    /// </summary>
    private bool TurnsToTable(Span<long> counts)
    {
        if (_laid is not { } laid || laid.Count < _judgeAt)
        {
            return false;
        }

        _judgeAt = 2 * laid.Count;
        if (!laid.Repeats())
        {
            return false;
        }

        _laid = null;
        try
        {
            for (int part = 0; part < LaidPairs<TValue>.Parts; part++)
            {
                LaidPairs<TValue>.Walk walk = laid.Of(part);
                while (walk.Next(out ReadOnlySpan<PairEntry<TValue>> run))
                {
                    foreach (ref readonly PairEntry<TValue> pair in run)
                    {
                        counts[pair.Group] += Add(pair.Group, pair.Value) ? 1 : 0;
                    }
                }
            }
        }
        catch (NoRoomException)
        {
            LetGoTable();
            _bits?.Release();
            _bits = null;
            counts.Clear();
            _laid = laid;
            return false;
        }

        laid.Release();
        _takes = null;
        return true;
    }

    /// <summary>The pairs a new table takes before it doubles.</summary>
    private const int FirstPairs = 16;

    /// <summary>Whether bits hold the pairs, which then have no numbers (<see cref="Unpack()"/>).</summary>
    internal DistinctBits? Bits => _bits;

    /// <summary>The account the pairs' blocks grow under from now on; none counts nothing.</summary>
    internal void Govern(TableArrays? account) => _account = account ?? TableArrays.Uncounted;

    /// <summary>Gives the pairs' blocks back to their account: the pairs are let go, and read no more.</summary>
    internal void Release()
    {
        LetGoTable();
        _bits?.Release();
        _bits = null;
        _laid?.Release();
        _laid = null;
        Scratch.Return(ref _ordered);
        Scratch.Return(ref _starts);
    }

    /// <summary>The pairs held; laid, one met twice counted twice.</summary>
    internal long Count => _laid?.Count ?? _bits?.Count ?? _count;

    /// <summary>The bytes of the pairs, the slots and the groups' chains, at their capacity; or the bits'.</summary>
    internal long Footprint =>
        (_laid?.Footprint ?? 0) + (_bits?.Footprint ?? 0) + ((long)_pairs.Length * Unsafe.SizeOf<Pair>()) + ((long)(_slots.Length + _first.Length) * sizeof(int)) + _tags.Length;

    /// <summary>Tells the pairs there are <paramref name="groups"/> groups at least from now on.</summary>
    internal void EnsureGroups(int groups)
    {
        _groups = Math.Max(_groups, groups);
        if (!_tags.IsDefault)
        {
            EnsureChains();
        }
    }

    /// <summary>Makes the first table, and room for the chain of every group.</summary>
    private void EnsureChains()
    {
        if (_tags.IsDefault)
        {
            MakeTable(0);
        }
        else if (_groups > _first.Length)
        {
            TableArrays.Resize(_account, ref _first, Scratch.Capacity(_groups, _first.Length));
        }
    }

    /// <summary>
    /// Adds the pair (<paramref name="group"/>, <paramref name="value"/>), of a group there is (<see cref="EnsureGroups"/>);
    /// whether it was new.
    /// </summary>
    /// <exception cref="NoRoomException">The table is to grow, and has no room to: the pair is not in it.</exception>
    internal bool Add(int group, TValue value)
    {
        if (_bits is { } bits)
        {
            long at = IntegerValues.AsLong(value);
            if (Covers(at, at, bits.Count))
            {
                return bits.Add(group, at);
            }
        }

        EnsureChains();
        return Insert(group, value);
    }

    /// <summary>
    /// Adds the pairs (<c>groups[i]</c>, <c>values[i]</c>), each new one counted at its group in <paramref name="counts"/>.
    /// </summary>
    /// <param name="groups">The groups.</param>
    /// <param name="values">Their values.</param>
    /// <param name="counts">The pairs of each group; of pairs laid, none.</param>
    /// <param name="parts">The part of each value by its number, a text's; empty for the values' own hash.</param>
    internal void AddMany(ReadOnlySpan<int> groups, ReadOnlySpan<TValue> values, Span<long> counts, ReadOnlySpan<byte> parts = default)
    {
        values = values[..groups.Length];
        if (_laid is { } laid && !TurnsToTable(counts))
        {
            Lay(laid, groups, values, parts);
            return;
        }

        _rows += groups.Length;
        if (Takes(values))
        {
            _bits!.Add(groups, values, counts);
            return;
        }

        EnsureChains();
        for (int i = 0; i < groups.Length; i++)
        {
            if (Insert(groups[i], values[i]))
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
        if (_laid is { } laid && !TurnsToTable(counts))
        {
            laid.Add(group, values);
            return;
        }

        _rows += values.Length;
        if (Takes(values))
        {
            counts[group] += _bits!.Add(group, values);
            return;
        }

        EnsureChains();
        for (int i = 0; i < values.Length; i++)
        {
            counts[group] += Insert(group, values[i]) ? 1 : 0;
            if (_bits is not null)
            {
                AddMany(group, values[(i + 1)..], counts);
                return;
            }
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
        if (bits.TryCover(_groups, least, most, BytesOf(pairs)))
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
        if (!IntegerValues.Are<TValue>() || _groups == 0)
        {
            return false;
        }

        ReadOnlySpan<Pair> pairs = _pairs.AsSpan(0, _count);
        (long least, long most) = Extremes();
        DistinctBits bits = new DistinctBits(_account);
        if (!bits.TryCover(_groups, least, most, BytesOf(_count)))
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
        _account.Return(_pairs);
        _account.Return(_slots);
        _account.Return(_tags);
        _account.Return(_first);
        _pairs = default;
        _slots = default;
        _tags = default;
        _first = default;
        _count = 0;
    }

    /// <summary>
    /// Makes an empty table that <paramref name="count"/> pairs, and one more, enter without growing it: all of it, or, refused
    /// room, none.
    /// </summary>
    private void MakeTable(int count)
    {
        int length = Math.Max(2 * FirstPairs, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((2 * (uint)count) + 2));
        int chains = Scratch.Capacity(Math.Max(1, _groups), 0);
        _account.Ahead(Blocks.BytesFor<Pair>(length / 2) + Blocks.BytesFor<int>(length) + Blocks.BytesFor<byte>(length) + Blocks.BytesFor<int>(chains));
        _pairs = _account.Rent<Pair>(length / 2, zeroed: false);
        _slots = _account.Rent<int>(length, zeroed: false);
        _tags = _account.Rent<byte>(length, zeroed: true);
        _first = _account.Rent<int>(chains, zeroed: true);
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
            Insert(group, value);
        }

        bits.Release();
    }

    /// <summary>Adds the pair to the table, which grows first when it is to: refused room, it holds what it held.</summary>
    private bool Insert(int group, TValue value)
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

        if ((_count + 1) * 2 > tags.Length)
        {
            // Bits may hold them all in less; or a table of twice the slots, where the pair has another home.
            if (Pack())
            {
                return Add(group, value);
            }

            Rehash(GroupKeys.Doubled(tags.Length));
            tags = _tags;
            mask = tags.Length - 1;
            shift = Shift(tags.Length);
            tag = Tag(spread, shift);
            at = (int)(spread >> shift);
            while (tags[at] != 0)
            {
                at = (at + 1) & mask;
            }
        }

        if (_count == pairs.Length)
        {
            TableArrays.Resize(_account, ref _pairs, GroupKeys.Doubled(_count));
            pairs = _pairs;
        }

        pairs[_count] = new Pair { Value = value, Group = group, Next = _first[group] };
        _first[group] = ++_count;
        tags[at] = tag;
        _slots[at] = _count;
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

    /// <summary>Adds the pairs of group <paramref name="from"/> of <paramref name="other"/> as group <paramref name="into"/>, its own alone read; each new one counted.</summary>
    internal void MergeGroup(DistinctPairs<TValue> other, int from, int into, Span<long> counts)
    {
        if (Joins(other))
        {
            counts[into] += _bits!.AddRow(other._bits!, from, into);
            return;
        }

        Walk walk = other.Of(from);
        while (walk.Next(out _, out TValue value))
        {
            if (Add(into, value))
            {
                counts[into]++;
            }
        }
    }

    /// <summary>Whether bits hold the pairs of both, these ones covering every value of <paramref name="other"/>'s.</summary>
    private bool Joins(DistinctPairs<TValue> other)
    {
        if (!IntegerValues.Are<TValue>() || other._bits is not { Count: > 0 } theirs || (_bits is null && _count > 0))
        {
            return false;
        }

        return Covers(theirs.Least, theirs.Most, Math.Max(Count, theirs.Count));
    }

    /// <summary>Adds the values of group <paramref name="from"/> to <paramref name="set"/>.</summary>
    internal void AddTo(DistinctValues<TValue> set, int from)
    {
        Walk walk = Of(from);
        while (walk.Next(out _, out TValue value))
        {
            _ = set.Add(value);
        }
    }

    /// <summary>
    /// Copies into <paramref name="into"/>, 64 values long at least, those of <paramref name="group"/> that
    /// <paramref name="share"/> holds, from where <paramref name="at"/> left them: 0 to begin, -1 once the last is copied.
    /// </summary>
    /// <returns>The values copied.</returns>
    internal int CopyShare(int group, HashShare share, ref long at, Span<TValue> into)
    {
        if (_laid is not null)
        {
            // Those of the share were put in the order of the groups as it began (Order).
            int from = _starts[group] + (int)at;
            int held = Math.Min(into.Length, _starts[group + 1] - from);
            _ordered.AsSpan(from, held).CopyTo(into);
            at = from + held == _starts[group + 1] ? -1 : at + held;
            return held;
        }

        if (_bits is { } bits)
        {
            return bits.CopyShare(group, share, ref at, into);
        }

        Block<Pair> pairs = _pairs;
        int number = at > 0 ? (int)at : group < _first.Length ? _first[group] : 0;
        int copied = 0;
        while (number != 0 && copied < into.Length)
        {
            ref readonly Pair pair = ref pairs[number - 1];
            if (share.Bits == 0 || share.Holds(DistinctValues<TValue>.Hash(pair.Value)))
            {
                into[copied++] = pair.Value;
            }

            number = pair.Next;
        }

        at = number == 0 ? -1 : number;
        return copied;
    }

    /// <summary>Puts the pairs laid that <paramref name="share"/> holds in the order of their groups, for each to be copied (<see cref="CopyShare"/>).</summary>
    internal void Order(HashShare share) => _laid?.Order(share, _groups, ref _ordered, ref _starts);

    // The values of a share of the pairs laid, group after group, and where each group's start.
    private ScratchBlock<TValue> _ordered;
    private ScratchBlock<int> _starts;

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
        internal Walk(DistinctPairs<TValue> of, int group)
        {
            _chain = group >= 0;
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

    /// <summary>
    /// Forgets every pair, the arrays kept at their length and the spares a <see cref="Keep"/> left given
    /// back: a table emptied into a spill, which the next fills to the same size.
    /// </summary>
    internal void Clear()
    {
        _groups = 0;
        if (_bits is { } bits)
        {
            bits.Clear();
            return;
        }

        _tags.Clear();
        _first.Clear();
        _count = 0;
    }

    /// <summary>
    /// Keeps the pairs of <paramref name="groups"/> alone, group <c>groups[i]</c> becoming group <c>i</c>, in the blocks they
    /// are in: it takes nothing, and is never refused.
    /// </summary>
    /// <remarks>
    /// The blocks keep the size they reached: a streaming group by keeps its open groups a batch at a time, and fitted to them,
    /// the slots and the pairs grew back by doubling every batch, a third of the cycles of the distinct users of each of 365
    /// days. Blocks new at every batch cost those 365 days 850 MiB of the large object heap, and a fifth of its time.
    /// </remarks>
    internal void Keep(ReadOnlySpan<int> groups)
    {
        if (_laid is { } laid)
        {
            // A group let go of has none: those of a span numbered whole that no row met.
            Scratch.Grow(ref _starts, Math.Max(1, _groups));
            Span<int> numbers = _starts.AsSpan(0, _groups);
            for (int i = 0; i < groups.Length; i++)
            {
                numbers[groups[i]] = i;
            }

            laid.Renumber(numbers);
            _groups = groups.Length;
            return;
        }

        _groups = groups.Length;
        if (_bits is { } bits)
        {
            bits.Keep(groups);
            return;
        }

        // The chains' heads tell for a while each group's new number plus one, or 0 for one that goes.
        Block<int> first = _first;
        first.Clear();
        for (int i = 0; i < groups.Length; i++)
        {
            if (groups[i] < first.Length)
            {
                first[groups[i]] = i + 1;
            }
        }

        Block<Pair> pairs = _pairs;
        int kept = 0;
        for (int number = 0; number < _count; number++)
        {
            int group = first[pairs[number].Group];
            if (group > 0)
            {
                pairs[kept++] = new Pair { Value = pairs[number].Value, Group = group - 1 };
            }
        }

        _count = kept;
        Reindex();
    }

    /// <summary>
    /// The value <c>v</c> of every pair becomes <c>numbers[v]</c>, which keeps two values two, in the blocks they are in: values
    /// that are numbers of others, most of them forgotten, which become the first ones.
    /// </summary>
    internal void Renumber(ReadOnlySpan<int> numbers)
    {
        if (_bits is { } bits)
        {
            ScratchBlock<ulong> row = default;
            Scratch.Grow(ref row, bits.Stride);
            bits.Renumber(numbers, row.AsSpan(0, bits.Stride));
            Scratch.Return(ref row);
            return;
        }

        foreach (ref Pair pair in _pairs.AsSpan(0, _count))
        {
            pair.Value = IntegerValues.Of<TValue>(numbers[(int)IntegerValues.AsLong(pair.Value)]);
        }

        Reindex();
    }

    /// <summary>The slots, the tags and the chains made again from the pairs, in the blocks they are in.</summary>
    private void Reindex()
    {
        _tags.Clear();
        _first.Clear();
        Block<Pair> pairs = _pairs;
        Block<int> first = _first;
        for (int number = 0; number < _count; number++)
        {
            ref Pair pair = ref pairs[number];
            pair.Next = first[pair.Group];
            first[pair.Group] = number + 1;
        }

        Place(_slots, _tags);
    }

    /// <summary>The slots at <paramref name="length"/>, a power of two, every pair placed again.</summary>
    private void Rehash(int length)
    {
        _account.Ahead(Blocks.BytesFor<byte>(length) + Blocks.BytesFor<int>(length));
        Block<byte> tags = _account.Rent<byte>(length, zeroed: true);
        Block<int> slots = _account.Rent<int>(length, zeroed: false);
        Place(slots, tags);
        _account.Return(_slots);
        _account.Return(_tags);
        _slots = slots;
        _tags = tags;
    }

    /// <summary>Every pair at its home, or the first free slot past it, in <paramref name="slots"/> whose <paramref name="tags"/> are clear.</summary>
    private void Place(Block<int> slots, Block<byte> tags)
    {
        int mask = tags.Length - 1;
        int shift = Shift(tags.Length);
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
    }

    /// <summary>A value, the group that saw it, and the number plus one of that group's pair before it.</summary>
    private struct Pair
    {
        public TValue Value;
        public int Group;
        public int Next;
    }
}
