using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using Vorticity.Buffers;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The distinct values of a distinct count of one group -- a count over the whole scan, which has no
/// key -- each once, in the slots of an open-addressing table. A
/// value lies in its slot: one seen before is found at the first read, where a pair of
/// <see cref="DistinctPairs{TValue}"/> was found behind a tag and a slot's number, three reads, each a
/// miss to memory once the table outgrew the caches; and a value takes its slot alone, where a pair
/// took its group and its chain too: 10^7 values of 32 bits take 134 MB, where their pairs took 369.
/// </summary>
/// <remarks>
/// A slot whose bits are all zero is free, so the value of those bits is held apart, by a flag. A
/// float lies as one pattern of bits per value, every NaN and both zeros made one, so that values a
/// count takes as equal are equal bit for bit. The slots probe linearly from a home among the top bits
/// of the value's hash, under seeds no column can aim at, at most half full: a run of homes is a run of
/// slots, which a doubling copies in order and a part of a parallel merge walks in every lane's table.
/// </remarks>
internal sealed class DistinctValues<TValue>
    where TValue : unmanaged, IEquatable<TValue>
{
    // The values, a power of two of slots at most half full.
    private Block<TValue> _slots;

    // The values in the slots.
    private int _count;

    // Whether the value whose bits are all zero was seen, which takes no slot.
    private bool _zero;

    // The top bits of the hash every value shares, a part's of a parallel merge, which a home skips.
    private readonly int _skip;

    // The account the slots grow under, the query's memory's.
    private TableArrays _account = TableArrays.Uncounted;

    // The seeds of the values' hash, the process's, kept here (KeyHash.SeededPair).
    private readonly KeyHash.PairSeeds _seeds = KeyHash.Seeds;

    /// <summary>
    /// Values whose slots take <paramref name="capacity"/> before they double, the top
    /// <paramref name="skip"/> bits of every hash the same: a part's (<see cref="AddPart"/>), whose homes,
    /// from the bits below, spread over the slots, where the top bits would have put them all in one
    /// run, a part's share of the slots, and probing would have walked it to its end.
    /// </summary>
    internal DistinctValues(int capacity = 0, int skip = 0)
    {
        // Made at its size, as the first array was: given back, it joins the pool.
        _slots = Blocks.Allocate<TValue>(Length(capacity));
        _skip = skip;
    }

    /// <summary>The bytes of the slots that take <paramref name="capacity"/> values before they double.</summary>
    internal static long FootprintOf(int capacity) => (long)Length(capacity) * Unsafe.SizeOf<TValue>();

    /// <summary>
    /// Makes the slots take <paramref name="capacity"/> values before they double, the values held placed again; past the
    /// query's budget when <paramref name="overdraw"/>, for a lane that writes the set to its scratch next.
    /// </summary>
    internal void Reserve(int capacity, bool overdraw = false)
    {
        if (Length(capacity) > _slots.Length)
        {
            Rehash(Length(capacity), overdraw);
        }
    }

    /// <summary>The least and the greatest value held, integers, one at least.</summary>
    internal (long Least, long Most) Extremes()
    {
        long least = _zero ? 0 : long.MaxValue;
        long most = _zero ? 0 : long.MinValue;
        foreach (TValue slot in _slots)
        {
            if (!IsFree(slot))
            {
                long value = IntegerValues.AsLong(slot);
                least = Math.Min(least, value);
                most = Math.Max(most, value);
            }
        }

        return (least, most);
    }

    /// <summary>Adds every value held, integers <paramref name="bits"/> covers, to its group 0.</summary>
    internal void AddTo(DistinctBits bits)
    {
        if (_zero)
        {
            bits.Add(0, 0L);
        }

        foreach (TValue slot in _slots)
        {
            if (!IsFree(slot))
            {
                bits.Add(0, IntegerValues.AsLong(slot));
            }
        }
    }

    /// <summary>The account the slots grow under from now on; none counts nothing.</summary>
    internal void Govern(TableArrays? account) => _account = account ?? TableArrays.Uncounted;

    /// <summary>The set moved to another lane's slot: its slots handed from its account to <paramref name="account"/>, which they grow under from now on.</summary>
    internal void MoveTo(TableArrays? account)
    {
        TableArrays to = account ?? TableArrays.Uncounted;
        _account.Hand(_slots, to);
        _account = to;
    }

    /// <summary>The values held.</summary>
    internal long Count => _count + (_zero ? 1 : 0);

    /// <summary>Whether the value whose bits are all zero is held, which no slot holds.</summary>
    internal bool HoldsZero => _zero;

    /// <summary>The bytes of the slots, at their capacity.</summary>
    internal long Footprint => (long)_slots.Length * Unsafe.SizeOf<TValue>();

    /// <summary>The bytes of the slots <paramref name="values"/> more values could make it take beside the ones it holds: 0 when they cannot make it double.</summary>
    internal long GrowthFor(int values) =>
        (_count + (long)values) * 2 > _slots.Length ? FootprintOf((int)Math.Min(_count + (long)values, int.MaxValue / 4)) : 0;

    /// <summary><see cref="GrowthFor(int)"/> for the values of <paramref name="other"/> (<see cref="MergeAll"/>), more than those held: the slots taken for those come first.</summary>
    internal long GrowthFor(DistinctValues<TValue> other) =>
        GrowthFor(other._count) is > 0 and long all ? all + (other._count > _count ? FootprintOf(other._count) : 0) : 0;

    /// <summary>Gives the slots back to their account: the values are let go, and read no more.</summary>
    internal void Release()
    {
        _account.Return(_slots);
        _slots = default;
        _count = 0;
        _zero = false;
    }

    /// <summary>Forgets every value, keeping the slots at their length: a set taken again for another group.</summary>
    internal void Clear()
    {
        _slots.Clear();
        _count = 0;
        _zero = false;
    }

    /// <summary>Adds every value held to <paramref name="pairs"/> as group <paramref name="group"/>'s; the pairs that were new.</summary>
    internal int AddTo(DistinctPairs<TValue> pairs, int group)
    {
        int added = _zero && pairs.Add(group, default) ? 1 : 0;
        foreach (TValue value in _slots)
        {
            if (!IsFree(value) && pairs.Add(group, value))
            {
                added++;
            }
        }

        return added;
    }

    /// <summary>Adds <paramref name="value"/>; whether it was new.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Add(TValue value)
    {
        value = Canonical(value);
        if (IsFree(value))
        {
            bool added = !_zero;
            _zero = true;
            return added;
        }

        return Insert(value, HashOf(value));
    }

    /// <summary>The bytes of the slots from which <see cref="AddMany"/> asks for the slots of the values to come: past a lane's share of its second level of cache.</summary>
    private const long AheadBytes = 1 << 20;

    /// <summary>The values <see cref="AddMany"/> hashes at a time, and how many of them ahead it asks for a slot.</summary>
    private const int Hashed = 128;
    private const int Ahead = 16;

    /// <summary>
    /// Adds <paramref name="values"/> one after the other; those that were new. Past <see cref="AheadBytes"/> of slots, where a
    /// value's slot is a miss of the caches, their hashes are taken first and each slot asked for <see cref="Ahead"/> values
    /// before it is read.
    /// </summary>
    internal long AddMany(ReadOnlySpan<TValue> values)
    {
        long added = 0;
        while (!values.IsEmpty && Sse.IsSupported && Footprint >= AheadBytes)
        {
            int count = Math.Min(values.Length, Hashed);
            added += AddAhead(values[..count]);
            values = values[count..];
        }

        foreach (TValue value in values)
        {
            added += Add(value) ? 1 : 0;
        }

        return added;
    }

    /// <summary>Adds <paramref name="values"/>, <see cref="Hashed"/> at most, each value's slot asked for ahead.</summary>
    [SkipLocalsInit]
    private unsafe long AddAhead(ReadOnlySpan<TValue> values)
    {
        Span<ulong> hashes = stackalloc ulong[Hashed];
        for (int i = 0; i < values.Length; i++)
        {
            hashes[i] = HashOf(Canonical(values[i]));
        }

        long added = 0;
        for (int i = 0; i < values.Length; i++)
        {
            // The slots as they are now: a value may have doubled them.
            if (i + Ahead < values.Length)
            {
                Sse.Prefetch0(Unsafe.AsPointer(ref _slots[Home(hashes[i + Ahead], Shift(_slots.Length))]));
            }

            TValue value = Canonical(values[i]);
            if (IsFree(value))
            {
                added += _zero ? 0 : 1;
                _zero = true;
            }
            else
            {
                added += Insert(value, hashes[i]) ? 1 : 0;
            }
        }

        return added;
    }

    /// <summary>Adds every value of <paramref name="other"/>, in the order its slots hold them.</summary>
    /// <returns>The values that were new.</returns>
    internal long MergeAll(DistinctValues<TValue> other)
    {
        long added = other._zero && !_zero ? 1 : 0;
        _zero |= other._zero;

        // The other's slots come in the order of the hashes, which these slots take their homes from too: into fewer slots,
        // its first values all fell in the first run, walked by each value after them.
        Reserve(Math.Max(_count, other._count));
        foreach (TValue value in other._slots)
        {
            if (!IsFree(value) && Insert(value, HashOf(value)))
            {
                added++;
            }
        }

        return added;
    }

    /// <summary>Adds those of <paramref name="values"/>, as a set held them, whose hash <paramref name="span"/> holds.</summary>
    internal void AddOf(ReadOnlySpan<TValue> values, HashSpan span)
    {
        foreach (TValue value in values)
        {
            ulong hash = HashOf(value);
            if (span.Holds(hash))
            {
                _ = Insert(value, hash);
            }
        }
    }

    /// <summary>
    /// Adds the values of <paramref name="lane"/> of part <paramref name="part"/> of
    /// <c>2^<paramref name="bits"/></c>, the top bits of their hash, <paramref name="bits"/> at least one:
    /// those of a run of homes, which lie from its first slot to the first free slot past its last. The
    /// lane's homes are the top bits (no <c>skip</c>); these values', the bits below
    /// <paramref name="bits"/> (a <c>skip</c> of <paramref name="bits"/>).
    /// </summary>
    internal void AddPart(DistinctValues<TValue> lane, int part, int bits)
    {
        Block<TValue> slots = lane._slots;
        int mask = slots.Length - 1;
        int laneBits = BitOperations.Log2((uint)slots.Length);
        int from = laneBits >= bits ? part << (laneBits - bits) : part >> (bits - laneBits);
        int to = laneBits >= bits ? (part + 1) << (laneBits - bits) : from + 1;
        int shift = 64 - bits;
        for (int at = from; at < to; at++)
        {
            if (!IsFree(slots[at]))
            {
                AddOfPart(slots[at], part, shift);
            }
        }

        // Past the run, the values of its homes that probing took further, the run of the last part
        // going on from the first slot: a table at most half full leaves a free slot before the run's.
        for (int at = to & mask; !IsFree(slots[at]); at = (at + 1) & mask)
        {
            AddOfPart(slots[at], part, shift);
        }
    }

    /// <summary>The cursor of <see cref="CopyPart"/> past a part's last value.</summary>
    internal const int PartDone = int.MaxValue;

    /// <summary>
    /// Copies the values of part <paramref name="part"/> of <c>2^<paramref name="bits"/></c>, the top bits
    /// of their hash, into <paramref name="into"/>, as they lie, walked as <see cref="AddPart"/> walks
    /// them: a run of homes, a stretch of the slots, then the values probing took past it. The set takes
    /// its homes from the top bits, no <c>skip</c>. The value of zero bits, which no slot holds, is not
    /// among them. <paramref name="at"/> is the slot to read next, -1 to start, <see cref="PartDone"/>
    /// once the part is copied: a part copied a page at a time.
    /// </summary>
    /// <returns>The values copied.</returns>
    internal int CopyPart(int part, int bits, ref int at, Span<TValue> into)
    {
        Block<TValue> slots = _slots;
        int mask = slots.Length - 1;
        int laneBits = BitOperations.Log2((uint)slots.Length);
        int from = laneBits >= bits ? part << (laneBits - bits) : part >> (bits - laneBits);
        int to = laneBits >= bits ? (part + 1) << (laneBits - bits) : from + 1;
        int shift = 64 - bits;
        int copied = 0;
        at = Math.Max(at, from);
        while (copied < into.Length)
        {
            // Within the run of homes a free slot is passed; past it, it ends the part. A table at most
            // half full leaves one before the walk comes round to the run again.
            TValue value = slots[at & mask];
            if (IsFree(value))
            {
                if (at >= to)
                {
                    at = PartDone;
                    break;
                }
            }
            else if ((int)(HashOf(value) >> shift) == part)
            {
                into[copied++] = value;
            }

            at++;
        }

        return copied;
    }

    /// <summary>Adds <paramref name="value"/>, not the free one, when the top bits past <paramref name="shift"/> of its hash are <paramref name="part"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddOfPart(TValue value, int part, int shift)
    {
        ulong hash = HashOf(value);
        if ((int)(hash >> shift) == part)
        {
            Insert(value, hash);
        }
    }

    /// <summary>Adds <paramref name="value"/>, not the free one, of hash <paramref name="hash"/>; whether it was new.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Insert(TValue value, ulong hash)
    {
        Block<TValue> slots = _slots;
        int mask = slots.Length - 1;
        int at = Home(hash, Shift(slots.Length));
        while (true)
        {
            TValue seen = slots[at];
            if (IsFree(seen))
            {
                break;
            }

            if (Same(seen, value))
            {
                return false;
            }

            at = (at + 1) & mask;
        }

        slots[at] = value;
        if (++_count * 2 > slots.Length)
        {
            Rehash(GroupKeys.Doubled(slots.Length));
        }

        return true;
    }

    /// <summary>
    /// The slots at <paramref name="length"/>, a power of two, every value placed again in the order the
    /// old slots hold them: by home but for the values of the last homes that probing took to the first
    /// slots, so that the new slots fill from their first to their last, as the old ones are read.
    /// </summary>
    private void Rehash(int length, bool overdraw = false)
    {
        Block<TValue> old = _slots;
        Block<TValue> slots = _account.Rent<TValue>(length, zeroed: true, overdraw);
        int mask = length - 1;
        int shift = Shift(length);
        foreach (TValue value in old)
        {
            if (!IsFree(value))
            {
                int at = Home(HashOf(value), shift);
                while (!IsFree(slots[at]))
                {
                    at = (at + 1) & mask;
                }

                slots[at] = value;
            }
        }

        _slots = slots;
        _account.Return(old);
    }

    /// <summary>The part of <c>2^<paramref name="bits"/></c> that <paramref name="value"/>, not the free one, falls in.</summary>
    internal static int PartOf(TValue value, int bits) => (int)(Hash(Canonical(value)) >> (64 - bits));

    /// <summary>The most slots a value lies past its home: the longest walk of a probe.</summary>
    internal int Farthest()
    {
        int farthest = 0;
        int mask = _slots.Length - 1;
        int shift = Shift(_slots.Length);
        for (int at = 0; at < _slots.Length; at++)
        {
            if (!IsFree(_slots[at]))
            {
                farthest = Math.Max(farthest, (at - Home(HashOf(_slots[at]), shift)) & mask);
            }
        }

        return farthest;
    }

    /// <summary>The home of a value of hash <paramref name="hash"/> under <paramref name="shift"/>: the top bits past those it shares with every value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Home(ulong hash, int shift) => (int)((hash << _skip) >> shift);

    /// <summary>The slots that take <paramref name="capacity"/> values at most half full: a power of two, 32 at least.</summary>
    private static int Length(int capacity) => Math.Max(32, (int)BitOperations.RoundUpToPowerOf2((uint)(2 * capacity)));

    /// <summary>The shift that leaves a hash's home among <paramref name="length"/> slots, a power of two: its top bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Shift(int length) => 64 - BitOperations.Log2((uint)length);

    /// <summary>
    /// A value's hash, under seeds drawn once a process: the top bits of a product the fold of its words
    /// went into, which hang on every bit of the value.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Hash(TValue value)
    {
        (ulong low, ulong high) = KeyWords.Of(value);
        return KeyHash.Pair(low, high, 0);
    }

    /// <summary><see cref="Hash"/> under the seeds the set keeps: the same hash, a row at a time.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong HashOf(TValue value)
    {
        (ulong low, ulong high) = KeyWords.Of(value);
        return KeyHash.SeededPair(low, high, 0, in _seeds);
    }

    /// <summary>A value as the bits it lies in: a float's one pattern a value, every NaN and both zeros made one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TValue Canonical(TValue value)
    {
        if (typeof(TValue) == typeof(double))
        {
            return Unsafe.BitCast<ulong, TValue>(KeyWords.Of(value).Low);
        }

        if (typeof(TValue) == typeof(float))
        {
            return Unsafe.BitCast<uint, TValue>((uint)KeyWords.Of(value).Low);
        }

        if (typeof(TValue) == typeof(Half))
        {
            return Unsafe.BitCast<ushort, TValue>((ushort)KeyWords.Of(value).Low);
        }

        return value;
    }

    /// <summary>Whether a slot holding <paramref name="value"/> is free: its bits all zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFree(TValue value) => Same(value, default);

    /// <summary>Whether two values, as they lie, are equal bit for bit; a value of more than eight bytes is an integer, its equality its bits'.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Same(TValue left, TValue right) => Unsafe.SizeOf<TValue>() switch
    {
        1 => Unsafe.BitCast<TValue, byte>(left) == Unsafe.BitCast<TValue, byte>(right),
        2 => Unsafe.BitCast<TValue, ushort>(left) == Unsafe.BitCast<TValue, ushort>(right),
        4 => Unsafe.BitCast<TValue, uint>(left) == Unsafe.BitCast<TValue, uint>(right),
        8 => Unsafe.BitCast<TValue, ulong>(left) == Unsafe.BitCast<TValue, ulong>(right),
        _ => left.Equals(right),
    };
}
