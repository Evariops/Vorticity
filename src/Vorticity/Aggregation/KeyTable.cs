using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Vorticity.Buffers;

namespace Vorticity.Aggregating;

/// <summary>
/// The groups of a fixed-width key of a word at most (a wider one goes to <see cref="WideKeyTable{TValue}"/>),
/// in a table the engine owns: a slot
/// holds a key and its group, a key's home slot is its hash modulo a prime, by the fast modulo the
/// runtime's dictionary takes. An integer is its own hash, folded to 32 bits, so that keys in a row
/// land in slots in a row and a regular stride spreads over the prime; a float its bits, one pattern
/// a value. A key whose home is taken goes to the first free slot of the home's line (64 bytes of
/// slots), and past a full line to the line's chain, in an array of its own.
/// </summary>
/// <remarks>
/// <para>
/// A key of eight bytes at most loses, before its fold, the low bits that every key the table held when
/// it was last placed had zero: keys at a stride of a power of two are then numbers in a row. Folded
/// whole, keys at a stride of 2²² past 2³² made runs of ten homes in a row, which a prime laid over
/// each other or apart by chance: 12 % of 10⁴ keys away from home under 17 929 slots, 73 % under 17 989,
/// none under 17 959.
/// </para>
/// </remarks>
/// <remarks>
/// <para>
/// The line bounds the probe: a run of keys in a row fills its lines, and a key that lands in it costs
/// a link of a chain, where a probe past the line would walk the run. Linear probing over the whole
/// table read hot keys in a row among keys spread over a range folded on
/// them (the bench's <c>drift</c>) three times slower than the dictionary, and keys at a stride of
/// 2²² or a permutation of the integers twice, both after a probe of 256 slots made it take a seed.
/// </para>
/// <para>
/// Keys can still be built to share their home modulo any prime: a chain of <see cref="MaxChain"/>
/// links makes the table take a seed of its own and place every key again by a mix of it, which keys
/// built against the identity cannot follow. Before the seed, a table that sends one key in eight to
/// its chains while it is past three tenths full doubles: two runs folded onto each other modulo a
/// prime a little smaller than their range lie apart modulo the next.
/// </para>
/// </remarks>
internal struct KeyTable<TValue>
    where TValue : unmanaged, IEquatable<TValue>
{
    /// <summary>The links of a chain past which the table takes a seed.</summary>
    private const int MaxChain = 64;

    /// <summary>The slots of a table's first growth: a prime.</summary>
    private const int FirstSlots = 31;

    // The slots, from the first word of a line of 64 bytes of their store: a line of slots is then
    // one of cache, where the data of an array of slots starts anywhere a word starts, and a slot of
    // 32 bytes lay across two lines one time in three.
    private Block<ulong> _store;
    private int _base;
    private int _length;
    private Block<int> _chains;
    private Block<Entry> _overflow;
    private int _overflowed;
    private ulong _multiplier;
    private ulong _seed;

    // The low bits no key had set when the table was last placed, which its homes leave out.
    private int _shift;
    private int _count;
    private int _growAt;

    // The keys from which its chains may have the table double again, once refused the room (Eases); 0 for any.
    private int _easesFrom;

    // Whether the table was cleared to keep some groups, a stream's or a cache's: it then fills to six tenths (Clear).
    private bool _carried;
    private readonly TableArrays? _account;

    public KeyTable()
    {
    }

    /// <summary>The slots, from the first line of their store; none before the first key.</summary>
    private readonly Span<Slot> Slots
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _length == 0 ? default : MemoryMarshal.CreateSpan(ref Unsafe.As<ulong, Slot>(ref Unsafe.Add(ref _store.GetReference(), _base)), _length);
    }

    /// <summary>A table that rents its blocks under a query's account and gives them back as it grows: a sub-table of the core.</summary>
    internal KeyTable(TableArrays account)
        : this() => _account = account;

    /// <summary>The account the table's blocks are rented under: none counts nothing.</summary>
    private readonly TableArrays Arrays => _account ?? TableArrays.Uncounted;

    /// <summary>The keys the table holds.</summary>
    internal readonly int Count => _count;

    /// <summary>
    /// The bytes the table would take more were <paramref name="more"/> new keys to come: past its fill (six
    /// tenths, a quarter for a short text's small table, <see cref="Roomy"/>) it doubles, its store and its
    /// chains twice what they hold. Its chains may make it grow sooner.
    /// </summary>
    internal readonly long GrowthFor(int more)
    {
        // Past three tenths full, a table whose chains hold keys may grow before six tenths.
        long fills = _overflowed > 0 ? Math.Min(_growAt, 3L * _length / 10) : _growAt;
        if (_count + (long)more <= fills)
        {
            return 0;
        }

        long bytes = Math.Max(2 * Footprint, (long)FirstSlots * Unsafe.SizeOf<Slot>());
        for (long fill = Math.Max(1, _growAt) * 2; _count + (long)more > fill; fill *= 2)
        {
            bytes *= 2;
        }

        return bytes;
    }

    /// <summary>Whether a chain grew long enough for the table to take a seed.</summary>
    internal readonly bool Seeded => _seed != 0;

    /// <summary>The bytes of the slots, the chains' heads and their links.</summary>
    internal readonly long Footprint =>
        ((long)_store.Length * sizeof(ulong)) + ((long)_chains.Length * sizeof(int)) + ((long)_overflow.Length * Unsafe.SizeOf<Entry>());

    /// <summary>The slots of a line: as many as 64 bytes hold, a power of two.</summary>
    /// <remarks>Inlined, a constant: the native compiler left it a call, a twentieth of the cycles of a group by of unique keys.</remarks>
    private static int Width
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Unsafe.SizeOf<Slot>() switch
        {
            <= 8 => 8,
            <= 16 => 4,
            <= 32 => 2,
            _ => 1,
        };
    }

    private static int WidthShift
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Width switch
        {
            8 => 3,
            4 => 2,
            2 => 1,
            _ => 0,
        };
    }

    /// <summary>The group of <paramref name="key"/>; when the key is new, <paramref name="next"/>, which it then holds.</summary>
    /// <remarks>
    /// A key whose home is free is in no line and no chain: it would have taken its home, which no
    /// key leaves. So a free home takes the key at once, and only a taken one searches.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetOrAdd(TValue key, int next)
    {
        Span<Slot> slots = Slots;
        if (slots.Length != 0)
        {
            ref Slot slot = ref slots[(int)Home(key)];
            if (slot.Group != 0)
            {
                if (slot.Key.Equals(key))
                {
                    return slot.Group - 1;
                }
            }
            else if (_count < _growAt)
            {
                slot.Key = key;
                slot.Group = next + 1;
                _count++;
                return next;
            }
        }

        return Search(key, next);
    }

    /// <summary>
    /// Each key's group where the key sits in its home slot, -1 where it does not (past its home, or
    /// absent), with no branch on the keys: the first pass over a batch,
    /// whose rows left go through <see cref="GetOrAdd"/> in their order. With <paramref name="ahead"/>
    /// rows, the slot of the row that far on is asked for first, its miss on its way while the rows
    /// before it compare (<see cref="Ahead"/>).
    /// </summary>
    /// <param name="keys">The keys of the batch.</param>
    /// <param name="groups">Each key's group, or -1.</param>
    /// <param name="homes">Room for each key's home slot, as many as the keys, when <paramref name="ahead"/> reads ahead.</param>
    /// <param name="ahead">How many rows on a slot is read before its row compares; 0 for none.</param>
    /// <param name="missed">Whether a key found no group: the rows left to the lookup, none when false.</param>
    internal readonly int FindAtHome(ReadOnlySpan<TValue> keys, Span<int> groups, Span<uint> homes, int ahead, out bool missed)
    {
        Span<Slot> slots = Slots;
        if (slots.Length == 0)
        {
            groups[..keys.Length].Fill(-1);
            missed = keys.Length > 0;
            return 0;
        }

        groups = groups[..keys.Length];

        // The table's fields in locals: a store to the homes could alias them for all the JIT knows.
        ulong seed = _seed;
        ulong prepared = Prepared(seed);
        ulong multiplier = _multiplier;
        uint length = (uint)slots.Length;
        int shift = _shift;

        // Every home is below the slots' length, by the fast modulo: no bound to check. A match is a
        // bit, and the group its mask over the slot's group plus one, less one: the JIT branched on
        // the choice of the group or -1, even with both at hand.
        ref Slot first = ref MemoryMarshal.GetReference(slots);
        int any = 0;
        if (ahead <= 0)
        {
            // No read ahead: each home probed as it is computed, none stored to be read back; with no
            // bit left out, a loop without the shift, a cycle a row.
            if (shift == 0 && Width == 2)
            {
                // A line of two slots, a key of 16 bytes: the key its home's neighbour took is found here
                // too, both slots compared and the group taken by masks, rather than in the search. Its
                // home alone sent a hundred short texts' rows to the search one time in five, re-hashed
                // there, a sixth of the cycles of a sum by them. The last line of a table of a
                // prime number of slots holds one: its home is then compared twice.
                uint last = length - 1;
                for (int i = 0; i < keys.Length; i++)
                {
                    uint at = HomeOf(keys[i], seed, prepared, multiplier, length, 0);
                    ref Slot home = ref Unsafe.Add(ref first, (nint)at);
                    ref Slot next = ref Unsafe.Add(ref first, (nint)Math.Min(at ^ 1, last));
                    int here = Unsafe.BitCast<bool, byte>(home.Key.Equals(keys[i]));
                    int there = Unsafe.BitCast<bool, byte>(next.Key.Equals(keys[i]));
                    int group = ((home.Group & -here) | (next.Group & -there)) - 1;
                    groups[i] = group;
                    any |= group;
                }
            }
            else if (shift == 0)
            {
                for (int i = 0; i < keys.Length; i++)
                {
                    ref Slot home = ref Unsafe.Add(ref first, (nint)HomeOf(keys[i], seed, prepared, multiplier, length, 0));
                    int match = Unsafe.BitCast<bool, byte>(home.Key.Equals(keys[i]));
                    int group = (home.Group & -match) - 1;
                    groups[i] = group;
                    any |= group;
                }
            }
            else
            {
                for (int i = 0; i < keys.Length; i++)
                {
                    ref Slot home = ref Unsafe.Add(ref first, (nint)HomeOf(keys[i], seed, prepared, multiplier, length, shift));
                    int match = Unsafe.BitCast<bool, byte>(home.Key.Equals(keys[i]));
                    int group = (home.Group & -match) - 1;
                    groups[i] = group;
                    any |= group;
                }
            }

            missed = any < 0;
            return 0;
        }

        homes = homes[..keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            homes[i] = HomeOf(keys[i], seed, prepared, multiplier, length, shift);
        }

        int sink = 0;
        int row = 0;
        for (int touched = keys.Length - ahead; row < touched; row++)
        {
            sink ^= Ahead(ref Unsafe.Add(ref first, (nint)homes[row + ahead]));
            ref Slot slot = ref Unsafe.Add(ref first, (nint)homes[row]);
            int match = Unsafe.BitCast<bool, byte>(slot.Key.Equals(keys[row]));
            int group = (slot.Group & -match) - 1;
            groups[row] = group;
            any |= group;
        }

        for (; row < keys.Length; row++)
        {
            ref Slot slot = ref Unsafe.Add(ref first, (nint)homes[row]);
            int match = Unsafe.BitCast<bool, byte>(slot.Key.Equals(keys[row]));
            int group = (slot.Group & -match) - 1;
            groups[row] = group;
            any |= group;
        }

        missed = any < 0;
        return sink;
    }

    /// <summary>
    /// Asks for the line of <paramref name="slot"/> ahead of the row that compares with it: a prefetch on x64, which
    /// waits for nothing; elsewhere a read of the slot's group, returned for the caller's sink so that the JIT keeps it,
    /// .NET exposing no prefetch on ARM64. On Zen 4 the read gained 1 to 10 % past a private cache where the prefetch
    /// gains 26 to 42 %, and 10<sup>6</sup> keys at a stride on one lane took 68.6 ms read ahead, 48.7 prefetched.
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

    /// <summary>Makes room for <paramref name="keys"/> keys without growing on the way.</summary>
    internal void Reserve(int keys)
    {
        long slots = ((10L * keys) / 6) + 1;
        if (!_carried && Roomy(slots))
        {
            slots = (4L * keys) + 1;
        }

        if (slots > _length)
        {
            Resize(PrimeAtLeast((int)Math.Min(int.MaxValue / 2, slots)));
        }
    }

    /// <summary>
    /// The slots a short text's table holds a quarter of at most, where any other holds six tenths: a
    /// hundred and twenty-eight keys. Past it, a table grows by the same primes as before, a quarter full
    /// sooner, and lands on the length six tenths would have given it: up to 8 192 slots, a stream of sorted
    /// names grew its table once more after its first read, where its reads allocate nothing
    /// (AllocationContractTests).
    /// </summary>
    private const int RoomySlots = 512;

    /// <summary>
    /// Whether a table of <paramref name="slots"/> slots fills to a quarter only: a short text's, while it is
    /// small. Six tenths full, a hundred texts lay a tenth of their keys in the chains, past a full line,
    /// each of their rows sent to the search; a quarter full, few.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Roomy(long slots) => typeof(TValue) == typeof(TextWord) && slots <= RoomySlots;

    /// <summary>
    /// The keys a table of <paramref name="length"/> slots holds before it doubles: a quarter of a small
    /// short text's table, six tenths of any other, and of every table cleared to keep groups (<see cref="Clear"/>).
    /// </summary>
    private readonly int FillOf(int length) => !_carried && Roomy(length) ? length / 4 : (int)(6L * length / 10);

    /// <summary>
    /// Forgets every key, keeping the slots and the seed, with room for <paramref name="room"/> keys: a table
    /// about to take as many keys as it held, beside those kept, doubles now, empty, rather than in the
    /// middle of its next batch (<see cref="WideKeyTable{TValue}.Clear"/>).
    /// </summary>
    internal void Clear(int room)
    {
        _store.Clear();
        _chains.Clear();
        _overflowed = 0;
        _count = 0;
        _easesFrom = 0;

        // A table cleared to keep some groups, a stream's from batch to batch or a cache's, fills to six tenths
        // from then on: a quarter full, a stream of sorted names grew its table once more after its first
        // read, where its reads allocate nothing (AllocationContractTests).
        if (!_carried)
        {
            _carried = true;
            _growAt = FillOf(_length);
        }

        if (_length > 0 && room > _growAt)
        {
            int length = _length;
            while (FillOf(length) < room)
            {
                length = PrimeAtLeast(GroupKeys.Doubled(length));
            }

            Resize(length);
        }
    }

    /// <summary>A key whose home is taken: the rest of the home's line, then the line's chain.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Search(TValue key, int next)
    {
        if (_length == 0)
        {
            Resize(FirstSlots);
        }

        Span<Slot> slots = Slots;
        uint at = Home(key);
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
                    Resize(PrimeAtLeast(GroupKeys.Doubled(slots.Length)));
                    return Search(key, next);
                }

                slot.Key = key;
                slot.Group = next + 1;
                _count++;
                return next;
            }

            if (slot.Key.Equals(key))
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
            if (entry.Key.Equals(key))
            {
                return entry.Group - 1;
            }

            links++;
        }

        // A new key past a full line: the table grows if it is full, or if its chains hold one key in
        // eight while it is past three tenths full, or takes a seed if the chain is long.
        if (_count >= _growAt || (8L * _overflowed > _count && 10L * _count > 3L * slots.Length && Eases()))
        {
            Resize(PrimeAtLeast(GroupKeys.Doubled(slots.Length)));
            return Search(key, next);
        }

        if (links >= MaxChain && _seed == 0)
        {
            _seed = (ulong)Random.Shared.NextInt64(1, long.MaxValue) | 1;
            Resize(slots.Length);
            return Search(key, next);
        }

        Chain(key, next + 1, at);
        _count++;
        return next;
    }

    /// <summary>
    /// The low bits no key of a sample of <paramref name="slots"/> and of <paramref name="overflow"/>
    /// sets, which the homes leave out; the sample ends at its first key with its lowest bit set. A key
    /// past the sample that sets one shares its home with its neighbour, which costs it a probe and no
    /// more: the shift only places keys. Counted at each key it came, an OR into the table made each
    /// insertion of 2×10⁷ unique keys wait on the one before, 1.06 times as long a group by; every
    /// key read at each growth, keys at a stride of 2²² that sat at home already took 1.02 times as long.
    /// </summary>
    private readonly int Shift(ReadOnlySpan<Slot> slots, ReadOnlySpan<Entry> overflow)
    {
        if (_seed != 0 || Unsafe.SizeOf<TValue>() > sizeof(ulong))
        {
            return 0;
        }

        ulong bits = 0;
        int step = Math.Max(1, slots.Length / SampledSlots);
        for (int at = 0; at < slots.Length && (bits & 1) == 0; at += step)
        {
            bits |= slots[at].Group != 0 ? KeyWords.Of(slots[at].Key).Low : 0;
        }

        foreach (Entry entry in overflow)
        {
            bits |= KeyWords.Of(entry.Key).Low;
        }

        return bits == 0 ? 0 : System.Numerics.BitOperations.TrailingZeroCount(bits);
    }

    /// <summary>The slots <see cref="Shift"/> samples, spread over the table: every slot of a smaller one.</summary>
    private const int SampledSlots = 2_048;

    /// <summary>The slot <paramref name="key"/> starts from: its folded bits, mixed under the seed once there is one, modulo the slots.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly uint Home(TValue key) => HomeOf(key, _seed, Prepared(_seed), _multiplier, (uint)_length, _shift);

    /// <summary>The seed a short text's word is homed by, prepared once (<see cref="TextWord.Prepared"/>); the seed itself for any other key.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Prepared(ulong seed) => typeof(TValue) == typeof(TextWord) ? TextWord.Prepared(seed) : seed;

    /// <summary>As <see cref="Home"/>, the table's seed, its preparation (<see cref="Prepared"/>), multiplier, length and shift given.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HomeOf(TValue key, ulong seed, ulong prepared, ulong multiplier, uint length, int shift)
    {
        (ulong low, ulong high) = KeyWords.Of(key);
        uint hash;
        if (typeof(TValue) == typeof(TextWord))
        {
            hash = TextWord.HomePrepared(low, high, prepared);
        }
        else if (seed != 0)
        {
            hash = (uint)((Unsafe.SizeOf<TValue>() <= sizeof(ulong) ? MergeHash.Of(low, seed) : MergeHash.Of(low, high, seed)) >> 32);
        }
        else if (Unsafe.SizeOf<TValue>() <= sizeof(uint))
        {
            hash = (uint)(low >> shift);
        }
        else
        {
            ulong folded = (low >> shift) ^ high;
            hash = (uint)(folded ^ (folded >> 32));
        }

        return SlotOf(hash, length, multiplier);
    }

    /// <summary>
    /// The slot of <paramref name="hash"/> among <paramref name="length"/>: a short text's word, mixed by
    /// rapidhash, by the high half of the hash times the length (Lemire's fast range), one multiplication;
    /// any other key by the hash modulo the prime length (<see cref="FastMod"/>), two, which keeps integers
    /// in a row in slots in a row.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint SlotOf(uint hash, uint length, ulong multiplier) =>
        typeof(TValue) == typeof(TextWord) ? (uint)(((ulong)hash * length) >> 32) : FastMod(hash, length, multiplier);

    /// <summary>
    /// Whether the table doubles for its chains alone, before it is full: with room to spare, and never past the budget, for it
    /// does without. Refused, it asks again once it holds an eighth more keys.
    /// </summary>
    /// <remarks>
    /// A table that doubled for being full is at three tenths of its new length, where its chains may have it double again: twice
    /// in a batch that had announced one (<see cref="GrowthFor"/>), the second a mebibyte past a budget of 4.
    /// </remarks>
    private bool Eases()
    {
        if (_count < _easesFrom)
        {
            return false;
        }

        if (Arrays.HasToSpare(2 * Footprint))
        {
            return true;
        }

        _easesFrom = _count + (_count / 8) + 1;
        return false;
    }

    /// <summary>Places every key again in <paramref name="length"/> slots, a prime, under the seed the table has.</summary>
    private void Resize(int length)
    {
        Block<ulong> oldStore = _store;
        Span<Slot> old = Slots;
        Block<int> chains = _chains;
        Block<Entry> overflow = _overflow;
        int overflowed = _overflowed;

        // The store a line longer than the slots, which start at its first line.
        _store = NewArray<ulong>(checked((int)((((long)length * Unsafe.SizeOf<Slot>()) + GroupRecords.Line - sizeof(ulong)) / sizeof(ulong))));
        _base = LineStart(_store);
        _length = length;
        _chains = NewArray<int>((length >> WidthShift) + 1);

        // Links to place again in an array of their own; none, the array kept, which the next chains
        // reuse: a cleared table's, else a doubling empty grew it again past the first read.
        bool kept = overflowed == 0;
        _overflow = kept ? overflow : NewArray<Entry>(overflowed);
        _overflowed = 0;
        _multiplier = (ulong.MaxValue / (uint)length) + 1;
        _growAt = FillOf(length);
        _easesFrom = 0;

        // The low bits no key has set, left out of the homes; under a seed, every bit goes to the mix.
        _shift = Shift(old, overflow.AsSpan(0, overflowed));
        foreach (Slot slot in old)
        {
            if (slot.Group != 0)
            {
                Place(slot.Key, slot.Group);
            }
        }

        for (int i = 0; i < overflowed; i++)
        {
            Place(overflow[i].Key, overflow[i].Group);
        }

        TableArrays arrays = Arrays;
        arrays.Return(oldStore);
        arrays.Return(chains);
        if (!kept)
        {
            arrays.Return(overflow);
        }
    }

    /// <summary>The word of <paramref name="store"/> a line of 64 bytes starts at.</summary>
    internal static unsafe int LineStart(Block<ulong> store)
    {
        nint address = (nint)Unsafe.AsPointer(ref store.GetReference());
        return (int)((-address & (GroupRecords.Line - 1)) / sizeof(ulong));
    }

    /// <summary>Gives the table's blocks back to its account: a sub-table split, whose groups another holds.</summary>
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
        _easesFrom = 0;
        _shift = 0;
    }

    /// <summary>A key of the table placed again: the first free slot of its line from its home, or its line's chain.</summary>
    private void Place(TValue key, int group)
    {
        Span<Slot> slots = Slots;
        uint at = Home(key);
        uint first = at & ~(uint)(Width - 1);
        uint end = Math.Min(first + (uint)Width, (uint)slots.Length);
        uint probe = at;
        do
        {
            ref Slot slot = ref slots[(int)probe];
            if (slot.Group == 0)
            {
                slot.Key = key;
                slot.Group = group;
                return;
            }

            probe = probe + 1 == end ? first : probe + 1;
        }
        while (probe != at);

        Chain(key, group, at);
    }

    /// <summary>Links a key at the head of the chain of the line of slot <paramref name="at"/>.</summary>
    private void Chain(TValue key, int group, uint at)
    {
        if (_overflowed == _overflow.Length)
        {
            Block<Entry> grown = NewArray<Entry>(Math.Max(16, 2 * _overflow.Length));
            _overflow.CopyTo(grown);
            Arrays.Return(_overflow);
            _overflow = grown;
        }

        ref int head = ref _chains[at >> WidthShift];
        _overflow[_overflowed] = new Entry { Key = key, Group = group, Next = head };
        head = ++_overflowed;
    }

    /// <summary>A block of the table's, zeroed, rented under its account.</summary>
    private readonly Block<T> NewArray<T>(int length)
        where T : unmanaged => Arrays.Rent<T>(length, zeroed: true);

    /// <summary><paramref name="value"/> modulo <paramref name="divisor"/> by a multiplication, as the runtime's dictionary takes it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint FastMod(uint value, uint divisor, ulong multiplier) =>
        (uint)(((((multiplier * value) >> 32) + 1) * divisor) >> 32);

    /// <summary>The least prime at or above <paramref name="least"/>: a stride of keys shares no factor with the slots.</summary>
    internal static int PrimeAtLeast(int least)
    {
        for (int candidate = least | 1; candidate < int.MaxValue; candidate += 2)
        {
            bool prime = true;
            for (int divisor = 3; (long)divisor * divisor <= candidate; divisor += 2)
            {
                if (candidate % divisor == 0)
                {
                    prime = false;
                    break;
                }
            }

            if (prime)
            {
                return candidate;
            }
        }

        return least;
    }

    /// <summary>A key and its group plus one: zero, the slots' first value, an empty slot.</summary>
    private struct Slot
    {
        public TValue Key;
        public int Group;
    }

    /// <summary>A key past a full line, its group plus one, and the next link of its line's chain plus one.</summary>
    private struct Entry
    {
        public TValue Key;
        public int Group;
        public int Next;
    }
}
