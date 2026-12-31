using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Vorticity.Buffers;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>
/// The groups of a key wider than a word, 16 or 32 bytes (a decimal, a UUID, a short text's word), in
/// slots of 8 bytes: the key's hash of 32 bits and its group, the key itself read from the keys of the
/// groups, which <see cref="FixedKeys{TValue}"/> holds anyway. Otherwise <see cref="KeyTable{TValue}"/>:
/// a key's home is its hash modulo a prime, the first free slot of the home's line past it, then the
/// line's chain, a seed past a chain of <see cref="MaxChain"/> links; every key lands where it would there.
/// </summary>
/// <remarks>
/// <para>
/// A slot of <see cref="KeyTable{TValue}"/> holds its key: 24 bytes for a short text's word, 32 for an
/// integer of 128 bits, which .NET aligns on 16, 40 for one of 256; two to a line of 64, or one; the key
/// held a second time in the groups' keys. With the table three tenths to six full, a group took 56 to
/// 96 bytes as a word, 69 to 123 as a UUID: what let a short text's words hold no more than a few
/// thousand groups (<see cref="ShortTextKeys"/>). Here a line holds eight slots, a table at most four
/// tenths full (<see cref="MostFull"/>), and a group takes 36 to 56. A key found pays a second read, the
/// key of the group its slot names, once the hash agrees: 32 bits, so that another key's group is read
/// one time in four billion. That read costs more than the cache it spares while the groups are few:
/// <see cref="FixedKeys{TValue}"/> moves its groups here past a few thousand of them, from slots that
/// hold their keys.
/// </para>
/// <para>
/// A growth places each slot again by the hash it keeps, reading no key; a seed hashes every key again,
/// read from the groups' keys.
/// </para>
/// </remarks>
internal struct WideKeyTable<TValue>
    where TValue : unmanaged, IEquatable<TValue>
{
    /// <summary>The links of a chain past which the table takes a seed.</summary>
    private const int MaxChain = 64;

    /// <summary>The slots of a table's first growth: a prime.</summary>
    private const int FirstSlots = 31;

    /// <summary>The slots of a line of 64 bytes.</summary>
    private const int Width = 8;

    /// <summary>
    /// The tenths of its slots a table holds before it doubles: four. Six full, as a table whose slots hold
    /// their keys, a quarter of the keys lay past their home slot, and every row of theirs paid the search.
    /// Against five and six tenths, measured at one lane: a sum by 10⁵ short texts over 10⁷
    /// rows ×1.135 and ×1.267 the time, a sum and a mean by them ×1.094 and ×1.183, 10⁶ UUIDs ×1.00 and
    /// ×1.105, 10⁶ names ×0.98 and ×1.00, for 9 % and 15 % less state; at fourteen lanes, ×0.95 to ×1.06.
    /// </summary>
    private const int MostFull = 4;

    private const int WidthShift = 3;

    // The slots, from the first word of a line of 64 bytes of their store, as KeyTable lays them.
    private Block<ulong> _store;
    private int _base;
    private int _length;
    private Block<int> _chains;
    private Block<Entry> _overflow;
    private int _overflowed;
    private ulong _multiplier;
    private ulong _seed;
    private int _count;
    private int _growAt;

    private readonly TableArrays? _account;

    public WideKeyTable()
    {
    }

    /// <summary>A table that rents its blocks under a query's account and gives them back as it grows.</summary>
    internal WideKeyTable(TableArrays account)
        : this() => _account = account;

    /// <summary>The account the table's blocks are rented under: none counts nothing.</summary>
    private readonly TableArrays Arrays => _account ?? TableArrays.Uncounted;

    /// <summary>The slots, from the first line of their store; none before the first key.</summary>
    private readonly Span<Slot> Slots
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _length == 0 ? default : MemoryMarshal.CreateSpan(ref Unsafe.As<ulong, Slot>(ref Unsafe.Add(ref _store.GetReference(), _base)), _length);
    }

    /// <summary>The keys the table holds.</summary>
    internal readonly int Count => _count;

    /// <summary>Whether a chain grew long enough for the table to take a seed.</summary>
    internal readonly bool Seeded => _seed != 0;

    /// <summary>The bytes of the slots, the chains' heads and their links.</summary>
    internal readonly long Footprint =>
        ((long)_store.Length * sizeof(ulong)) + ((long)_chains.Length * sizeof(int)) + ((long)_overflow.Length * Unsafe.SizeOf<Entry>());


    /// <summary>
    /// The group of <paramref name="key"/>, the groups' keys in <paramref name="keys"/>; when the key is new,
    /// <paramref name="next"/>, which it then holds, and which the caller's keys hold from then on.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetOrAdd(TValue key, int next, ReadOnlySpan<TValue> keys) => GetOrAdd(key, HashOf(key, _seed), next, keys);

    /// <summary>The seed the keys are hashed under: a hash taken under another is no longer theirs.</summary>
    internal readonly ulong Seed => _seed;

    /// <summary>
    /// <see cref="GetOrAdd(TValue, int, ReadOnlySpan{TValue})"/> of a key whose <paramref name="hash"/>
    /// the home pass took under the table's <see cref="Seed"/>: a wide key hashed once where a new one was
    /// hashed three times, its home looked at, then its slot, then its line (q10's tuples).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetOrAdd(TValue key, uint hash, int next, ReadOnlySpan<TValue> keys)
    {
        Span<Slot> slots = Slots;
        if (slots.Length != 0)
        {
            ref Slot slot = ref slots[(int)KeyTable<TValue>.SlotOf(hash, (uint)slots.Length, _multiplier)];
            if (slot.Group != 0)
            {
                if (slot.Hash == hash && keys[slot.Group - 1].Equals(key))
                {
                    return slot.Group - 1;
                }
            }
            else if (_count < _growAt)
            {
                slot.Hash = hash;
                slot.Group = next + 1;
                _count++;
                return next;
            }
        }

        return Search(key, hash, next, keys);
    }

    /// <summary>
    /// Each key's group where the key sits in its home slot, -1 where it does not, with no branch on the
    /// keys, as <see cref="KeyTable{TValue}.FindAtHome"/> finds them: the slot's hash compared, then the
    /// key of the group it names, the first group's read where it names none.
    /// </summary>
    /// <param name="keys">The keys of the batch.</param>
    /// <param name="groups">Each key's group, or -1.</param>
    /// <param name="hashes">Room for each key's hash, as many as the keys: filled, for the keys missed to be added under it while <see cref="Seed"/> holds.</param>
    /// <param name="ahead">How many rows on a slot is read before its row compares; 0 for none.</param>
    /// <param name="held">The keys of the groups.</param>
    /// <param name="missed">Whether a key found no group: the rows left to the lookup, none when false.</param>
    internal readonly int FindAtHome(ReadOnlySpan<TValue> keys, Span<int> groups, Span<uint> hashes, int ahead, ReadOnlySpan<TValue> held, out bool missed) =>
        FindAtHome(keys, groups, hashes, ahead, given: false, held, out missed);

    /// <summary>
    /// <see cref="FindAtHome(ReadOnlySpan{TValue}, Span{int}, Span{uint}, int, ReadOnlySpan{TValue}, out bool)"/>,
    /// the keys' hashes under the table's seed already in <paramref name="hashes"/> when
    /// <paramref name="given"/>: the hashes a core's entries carry, read where the words were folded again.
    /// </summary>
    internal readonly int FindAtHome(ReadOnlySpan<TValue> keys, Span<int> groups, Span<uint> hashes, int ahead, bool given, ReadOnlySpan<TValue> held, out bool missed)
    {
        Span<Slot> slots = Slots;
        if (slots.Length == 0 || held.IsEmpty)
        {
            groups[..keys.Length].Fill(-1);
            missed = keys.Length > 0;
            if (!given && hashes.Length >= keys.Length)
            {
                for (int i = 0; i < keys.Length; i++)
                {
                    hashes[i] = HashOf(keys[i], _seed);
                }
            }

            return 0;
        }

        groups = groups[..keys.Length];
        ulong seed = _seed;
        ulong prepared = Prepared(seed);
        ulong multiplier = _multiplier;
        uint length = (uint)slots.Length;
        ref Slot first = ref MemoryMarshal.GetReference(slots);
        ref TValue firstKey = ref MemoryMarshal.GetReference(held);
        int any = 0;
        if (ahead <= 0)
        {
            // Every row's slot first, its group where the hash agrees, then every candidate's key: two
            // loops, no read of a key waiting on its row's read of a slot. In one loop, a count by a
            // million UUIDs at one lane took 1.06 times as long as slots that hold their keys; in two,
            // 0.86 of one loop's time. Each hash kept for the keys missed, where
            // the caller has room for them.
            bool keep = hashes.Length >= keys.Length;
            for (int i = 0; i < keys.Length; i++)
            {
                uint hash;
                if (given)
                {
                    hash = hashes[i];
                }
                else
                {
                    hash = HashOf(keys[i], seed, prepared);
                    if (keep)
                    {
                        hashes[i] = hash;
                    }
                }

                ref Slot home = ref Unsafe.Add(ref first, (nint)KeyTable<TValue>.SlotOf(hash, length, multiplier));
                groups[i] = (home.Group & -Unsafe.BitCast<bool, byte>(home.Hash == hash)) - 1;
            }

            for (int i = 0; i < keys.Length; i++)
            {
                int candidate = groups[i];
                int same = Unsafe.BitCast<bool, byte>(Unsafe.Add(ref firstKey, (nint)(uint)(candidate & ~(candidate >> 31))).Equals(keys[i]));
                int group = ((candidate + 1) & -same) - 1;
                groups[i] = group;
                any |= group;
            }

            missed = any < 0;
            return 0;
        }

        hashes = hashes[..keys.Length];
        if (!given)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                hashes[i] = HashOf(keys[i], seed, prepared);
            }
        }

        int sink = 0;
        int row = 0;
        for (int touched = keys.Length - ahead; row < touched; row++)
        {
            sink ^= Ahead(ref Unsafe.Add(ref first, (nint)KeyTable<TValue>.SlotOf(hashes[row + ahead], length, multiplier)));
            int group = Found(ref first, ref firstKey, hashes[row], keys[row], length, multiplier);
            groups[row] = group;
            any |= group;
        }

        for (; row < keys.Length; row++)
        {
            int group = Found(ref first, ref firstKey, hashes[row], keys[row], length, multiplier);
            groups[row] = group;
            any |= group;
        }

        missed = any < 0;
        return sink;
    }

    /// <summary>
    /// Asks for the line of <paramref name="slot"/> ahead of the row that compares with it, as
    /// <see cref="KeyTable{TValue}.FindAtHome"/> does: a prefetch on x64, a read of its group elsewhere, returned for the
    /// caller's sink.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe int Ahead(ref Slot slot)
    {
        if (Sse.IsSupported)
        {
            Sse.Prefetch0(Unsafe.AsPointer(ref slot));
            return 0;
        }

        return slot.Group;
    }

    /// <summary>
    /// The group of <paramref name="key"/> if it sits in its home slot, else -1: the slot's group where its
    /// hash agrees, then that group's key compared, both as masks rather than branches.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Found(ref Slot first, ref TValue firstKey, uint hash, TValue key, uint length, ulong multiplier)
    {
        ref Slot home = ref Unsafe.Add(ref first, (nint)KeyTable<TValue>.SlotOf(hash, length, multiplier));
        int candidate = (home.Group & -Unsafe.BitCast<bool, byte>(home.Hash == hash)) - 1;
        int same = Unsafe.BitCast<bool, byte>(Unsafe.Add(ref firstKey, (nint)(uint)(candidate & ~(candidate >> 31))).Equals(key));
        return ((candidate + 1) & -same) - 1;
    }

    /// <summary>Makes room for <paramref name="keys"/> keys without growing on the way.</summary>
    internal void Reserve(int keys)
    {
        long slots = ((10L * keys) / MostFull) + 1;
        if (slots > _length)
        {
            Resize(KeyTable<TValue>.PrimeAtLeast((int)Math.Min(int.MaxValue / 2, slots)));
        }
    }

    /// <summary>Forgets every key, in the blocks it holds: a table cleared to take some of them back (<see cref="Put"/>).</summary>
    internal void Clear()
    {
        _store.Clear();
        _chains.Clear();
        _overflowed = 0;
        _count = 0;
    }

    /// <summary>
    /// Puts back <paramref name="key"/>, one of those a table held before it was cleared, as group <paramref name="group"/>: in
    /// the room they had, which some of them never outgrow.
    /// </summary>
    internal void Put(TValue key, int group)
    {
        Place(HashOf(key, _seed), group + 1);
        _count++;
    }

    /// <summary>Makes room for <paramref name="keys"/> keys, if there is memory for it now; the table grows later otherwise, as they come.</summary>
    internal void TryReserve(int keys)
    {
        if (_length > 0 && keys > _growAt)
        {
            int length = _length;
            while ((int)(MostFull * (long)length / 10) < keys)
            {
                length = KeyTable<TValue>.PrimeAtLeast(GroupKeys.Doubled(length));
            }

            // The slots and the chains' heads; the links, of the few keys whose line is full, may still be refused.
            if (Arrays.TryAhead(Blocks.BytesFor<Slot>(length) + Blocks.BytesFor<int>((length >> WidthShift) + 1)))
            {
                try
                {
                    Resize(length);
                }
                catch (NoRoomException)
                {
                    Arrays.AsksNothing();
                }
            }
        }
    }

    /// <summary>Gives the table's arrays back to its account: a sub-table split, whose groups another holds.</summary>
    internal void Release()
    {
        TableArrays arrays = Arrays;
        arrays.Return(_store);
        arrays.Return(_chains);
        arrays.Return(_overflow);
        _store = default;
        _base = 0;
        _length = 0;
        _chains = default;
        _overflow = default;
        _overflowed = 0;
        _count = 0;
        _growAt = 0;
    }

    /// <summary>A key whose home is taken: the rest of the home's line, then the line's chain.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Search(TValue key, int next, ReadOnlySpan<TValue> keys) => Search(key, HashOf(key, _seed), next, keys);

    /// <summary>
    /// <see cref="Search(TValue, int, ReadOnlySpan{TValue})"/> of a key whose <paramref name="hash"/> was
    /// taken under the table's seed, which a resize keeps and a new seed does not.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Search(TValue key, uint hash, int next, ReadOnlySpan<TValue> keys)
    {
        if (_length == 0)
        {
            Resize(FirstSlots);
        }

        Span<Slot> slots = Slots;
        uint at = KeyTable<TValue>.SlotOf(hash, (uint)slots.Length, _multiplier);
        uint first = at & ~(uint)(Width - 1);
        uint end = Math.Min(first + (uint)Width, (uint)slots.Length);
        uint probe = at;
        do
        {
            ref Slot slot = ref slots[(int)probe];
            if (slot.Group == 0)
            {
                if (_count >= _growAt)
                {
                    Resize(KeyTable<TValue>.PrimeAtLeast(GroupKeys.Doubled(slots.Length)));
                    return Search(key, hash, next, keys);
                }

                slot.Hash = hash;
                slot.Group = next + 1;
                _count++;
                return next;
            }

            if (slot.Hash == hash && keys[slot.Group - 1].Equals(key))
            {
                return slot.Group - 1;
            }

            probe = probe + 1 == end ? first : probe + 1;
        }
        while (probe != at);

        int links = 0;
        for (int link = _chains[at >> WidthShift]; link != 0; link = _overflow[link - 1].Next)
        {
            ref Entry entry = ref _overflow[link - 1];
            if (entry.Hash == hash && keys[entry.Group - 1].Equals(key))
            {
                return entry.Group - 1;
            }

            links++;
        }

        // A new key past a full line: the table grows if it is full, or if its chains hold one key in
        // eight while it is past three tenths full, or takes a seed if the chain is long.
        if (_count >= _growAt || (8L * _overflowed > _count && 10L * _count > 3L * slots.Length))
        {
            Resize(KeyTable<TValue>.PrimeAtLeast(GroupKeys.Doubled(slots.Length)));
            return Search(key, hash, next, keys);
        }

        // A new seed: the key hashed again under it.
        if (links >= MaxChain && _seed == 0)
        {
            Reseed((ulong)Random.Shared.NextInt64(1, long.MaxValue) | 1, keys);
            return Search(key, next, keys);
        }

        Chain(hash, next + 1, at);
        _count++;
        return next;
    }

    /// <summary>Hashes every key again under <paramref name="seed"/>, which has the hash of a word on none of them known. Refused room, the table is as it was.</summary>
    internal void Reseed(ulong seed, ReadOnlySpan<TValue> keys) => Resize(Math.Max(_length, FirstSlots), seed, keys);

    /// <summary>
    /// The 32 bits a key is homed by and its slot keeps: as <see cref="KeyTable{TValue}"/> homes a key wider
    /// than a word, its two words folded, mixed under the seed once there is one, a short text's by
    /// rapidhash (<see cref="TextWord.HomePrepared"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HashOf(TValue key, ulong seed) => HashOf(key, seed, Prepared(seed));

    /// <summary>The seed a short text's word is homed by, prepared once a batch (<see cref="TextWord.Prepared"/>); the seed itself for any other key.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Prepared(ulong seed) => typeof(TValue) == typeof(TextWord) ? TextWord.Prepared(seed) : seed;

    /// <summary>As <see cref="HashOf(TValue, ulong)"/>, the seed already prepared.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HashOf(TValue key, ulong seed, ulong prepared)
    {
        (ulong low, ulong high) = KeyWords.Of(key);
        if (typeof(TValue) == typeof(TextWord))
        {
            return TextWord.HomePrepared(low, high, prepared);
        }

        if (seed != 0)
        {
            return (uint)(MergeHash.Of(low, high, seed) >> 32);
        }

        ulong folded = low ^ high;
        return (uint)(folded ^ (folded >> 32));
    }

    /// <summary>The slots at <paramref name="length"/>, a prime, every key placed again by the hash it keeps. Refused room, the table is as it was.</summary>
    private void Resize(int length) => Resize(length, _seed, default);

    /// <summary><see cref="Resize(int)"/>, each key hashed again under <paramref name="seed"/> when their <paramref name="keys"/> are given.</summary>
    private void Resize(int length, ulong seed, ReadOnlySpan<TValue> keys)
    {
        WideKeyTable<TValue> before = this;
        bool moved = false;
        try
        {
            Move(length, seed, keys, in before);
            moved = true;
        }
        finally
        {
            if (moved)
            {
                // Links placed again in a block of their own; with none, the one there was, which the next chains fill.
                before.GiveBut(in this, before._overflowed == 0);
            }
            else
            {
                before._overflow = before._overflowed == 0 ? _overflow : before._overflow;
                GiveBut(in before, before._overflowed == 0);
                this = before;
            }
        }
    }

    /// <summary>Gives back the blocks that are not <paramref name="other"/>'s; the links' as well, unless <paramref name="shared"/>.</summary>
    private readonly void GiveBut(in WideKeyTable<TValue> other, bool shared)
    {
        TableArrays arrays = Arrays;
        if (!_store.SameBytes(other._store))
        {
            arrays.Return(_store);
        }

        if (!_chains.SameBytes(other._chains))
        {
            arrays.Return(_chains);
        }

        if (!shared && !_overflow.SameBytes(other._overflow))
        {
            arrays.Return(_overflow);
        }
    }

    private void Move(int length, ulong seed, ReadOnlySpan<TValue> keys, in WideKeyTable<TValue> from)
    {
        // The store a line longer than the slots, which start at its first line.
        _store = NewArray<ulong>(checked(length + (GroupRecords.Line / sizeof(ulong)) - 1));
        _base = KeyTable<TValue>.LineStart(_store);
        _length = length;
        _chains = NewArray<int>((length >> WidthShift) + 1);
        if (from._overflowed > 0)
        {
            _overflow = NewArray<Entry>(from._overflowed);
        }

        _overflowed = 0;
        _multiplier = (ulong.MaxValue / (uint)length) + 1;
        _growAt = (int)(MostFull * (long)length / 10);
        _seed = seed;
        foreach (Slot slot in from.Slots)
        {
            if (slot.Group != 0)
            {
                Place(keys.IsEmpty ? slot.Hash : HashOf(keys[slot.Group - 1], seed), slot.Group);
            }
        }

        foreach (Entry link in from._overflow.AsSpan(0, from._overflowed))
        {
            Place(keys.IsEmpty ? link.Hash : HashOf(keys[link.Group - 1], seed), link.Group);
        }
    }

    /// <summary>A slot placed again: the first free slot of its line from its home, or its line's chain.</summary>
    private void Place(uint hash, int group)
    {
        Span<Slot> slots = Slots;
        uint at = KeyTable<TValue>.SlotOf(hash, (uint)slots.Length, _multiplier);
        uint first = at & ~(uint)(Width - 1);
        uint end = Math.Min(first + (uint)Width, (uint)slots.Length);
        uint probe = at;
        do
        {
            ref Slot slot = ref slots[(int)probe];
            if (slot.Group == 0)
            {
                slot.Hash = hash;
                slot.Group = group;
                return;
            }

            probe = probe + 1 == end ? first : probe + 1;
        }
        while (probe != at);

        Chain(hash, group, at);
    }

    /// <summary>Links a key at the head of the chain of the line of slot <paramref name="at"/>.</summary>
    private void Chain(uint hash, int group, uint at)
    {
        if (_overflowed == _overflow.Length)
        {
            Block<Entry> grown = NewArray<Entry>(Math.Max(16, 2 * _overflow.Length));
            _overflow.CopyTo(grown);
            Arrays.Return(_overflow);
            _overflow = grown;
        }

        ref int head = ref _chains[at >> WidthShift];
        _overflow[_overflowed] = new Entry { Hash = hash, Group = group, Next = head };
        head = ++_overflowed;
    }

    /// <summary>A block of the table's, zeroed, rented under its account.</summary>
    private readonly Block<T> NewArray<T>(int length)
        where T : unmanaged => Arrays.Rent<T>(length, zeroed: true);

    /// <summary>A key's hash and its group plus one: zero, the slots' first value, an empty slot.</summary>
    private struct Slot
    {
        public uint Hash;
        public int Group;
    }

    /// <summary>A key past a full line: its hash, its group plus one, and the next link of its line's chain plus one.</summary>
    private struct Entry
    {
        public uint Hash;
        public int Group;
        public int Next;
    }
}
