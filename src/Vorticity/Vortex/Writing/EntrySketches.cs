using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Vorticity.Aggregating;
using Vorticity.Buffers;

namespace Vorticity.Writing;

/// <summary>
/// The quantile sketches of one measure of a column's counts, one an entry, on the grid of
/// <see cref="ColumnCountsBuilder.SketchBits"/>, held together: a window of counts an entry and a sign, the counts of the
/// buckets its values fall in and of those between them, and each entry's zeros. An entry's sketch encodes to the bytes
/// <see cref="QuantileSketch.Encode"/> writes of a sketch of the same values, the sketches' encoding being their buckets in
/// order whatever form a sketch keeps them in.
/// </summary>
/// <remarks>
/// <para>
/// A row's value is counted for every column that keeps counts and every measure: its bucket is found once a batch
/// (<see cref="Buckets(ReadOnlySpan{double}, ReadOnlySpan{byte}, Span{int})"/>), and counting it is then an addition at a
/// place its entry's window gives. The buckets of every entry in one hash table, as they were, took a probe of a few
/// megabytes a row, a tenth of a compaction.
/// </para>
/// <para>
/// A window spans <see cref="MostBuckets"/> buckets at most, values 2^64 apart; a value further from its entry's others is
/// counted in a table apart, as is what passes a count of 32 bits. The counts take a byte each until one passes it, then
/// two, then four: the sketches of every measure of every column are counted in turn, batch after batch, more of them than
/// the caches hold, and what a batch reads back of each is the narrower. The blocks come from the pool at lengths of powers of
/// two, which the next object's counts take again, and go back when the counts are done.
/// </para>
/// </remarks>
internal sealed class EntrySketches(int bits, MemoryAccount account) : IDisposable
{
    // Whom the blocks are counted for: until the sketches are sealed, an account that may refuse, which leaves them as they were.
    private MemoryAccount _account = account;

    /// <summary>The bucket of a row that holds no value: it is counted nowhere.</summary>
    internal const int NoValue = int.MinValue;

    // The buckets of the values that lie on no side of the grid, past every index of it (17 bits), of either sign.
    private const int NotANumber = int.MinValue + 1;
    private const int Zero = int.MaxValue;

    /// <summary>The buckets a window starts at, an octave of values, and those it holds at most: 16 KiB of counts.</summary>
    private const int FirstBuckets = 64;

    /// <inheritdoc cref="FirstBuckets"/>
    internal const int MostBuckets = 4_096;

    // A slot no key holds; and the bit of a key whose bucket is a positive value's, which sorts a sketch's negative store
    // before its positive one, each by its indices.
    private const long Free = -1;
    private const long Positive = 1L << 31;
    private const int FirstSlots = 1_024;

    // Two windows an entry, its positive values' then its negative ones', and the counts they are windows of, one after the
    // other in the order they were made: a window that grows is made again past the others.
    private Block<Window> _windows;
    private Block<byte> _dense;
    private int _denseUsed;

    // The bytes of a count of the windows: 1, 2 or 4, as wide as the greatest asks for.
    private int _width = 1;

    // The buckets out of their window's reach, a key a slot or Free, and their counts, half the slots full at most; the bits
    // of a slot's hash.
    private Block<long> _keys;
    private Block<long> _counts;
    private int _held;
    private int _hashBits;

    // Each entry's zeros, plus one for an entry a value reached, NaN or not, which has a sketch; 0 for one none reached.
    private Block<long> _zeros;

    // Once sealed with buckets out of a window's reach, every bucket in order at the front of the table's blocks, and where
    // each entry's start; the bytes of one encoded.
    private Block<int> _starts;
    private Block<byte> _encoded;

    /// <summary>The counts <c>[At, At + Length)</c> of the buckets from <paramref name="Base"/>; of none before its first value.</summary>
    private readonly record struct Window(int At, int Base, int Length);

    /// <summary>
    /// The bucket of each of <paramref name="values"/>: its index on the grid of <see cref="ColumnCountsBuilder.SketchBits"/>
    /// when it is positive, the index's complement when it is negative, and a mark for a zero, a NaN and a row that holds no
    /// value, 0 in <paramref name="valid"/> unless that is empty.
    /// </summary>
    internal static void Buckets(ReadOnlySpan<double> values, ReadOnlySpan<byte> valid, Span<int> into)
    {
        int shift = QuantileSketch.ShiftOf(ColumnCountsBuilder.SketchBits);
        for (int row = 0; row < values.Length; row++)
        {
            into[row] = BucketOf(values[row], shift);
        }

        Unvalued(valid, into);
    }

    /// <summary><see cref="Buckets(ReadOnlySpan{double}, ReadOnlySpan{byte}, Span{int})"/> of integers, <paramref name="signed"/> or unsigned as their bits.</summary>
    internal static void Buckets(ReadOnlySpan<long> values, bool signed, ReadOnlySpan<byte> valid, Span<int> into)
    {
        int shift = QuantileSketch.ShiftOf(ColumnCountsBuilder.SketchBits);
        if (signed)
        {
            for (int row = 0; row < values.Length; row++)
            {
                into[row] = BucketOf(values[row], shift);
            }
        }
        else
        {
            for (int row = 0; row < values.Length; row++)
            {
                into[row] = BucketOf((ulong)values[row], shift);
            }
        }

        Unvalued(valid, into);
    }

    private static int BucketOf(double value, int shift) =>
        value > 0 ? QuantileSketch.Index(value, shift)
        : value < 0 ? ~QuantileSketch.Index(-value, shift)
        : value == 0 ? Zero
        : NotANumber;

    private static void Unvalued(ReadOnlySpan<byte> valid, Span<int> buckets)
    {
        for (int row = 0; row < valid.Length; row++)
        {
            buckets[row] = valid[row] == 0 ? NoValue : buckets[row];
        }
    }

    /// <summary>
    /// Counts each row's value, by its bucket (<see cref="Buckets(ReadOnlySpan{double}, ReadOnlySpan{byte}, Span{int})"/>),
    /// into the sketch of its entry, one of the first <paramref name="held"/>.
    /// </summary>
    internal void Add(int held, ReadOnlySpan<int> entries, ReadOnlySpan<int> buckets)
    {
        if (held > _zeros.Length)
        {
            Blocks.Resize(_account, ref _zeros, Blocks.Grown(held, _zeros.Length));
            Blocks.Resize(_account, ref _windows, 2 * _zeros.Length);
        }

        // The rows counted at the width the counts have, until one passes it: the rest at the next.
        for (int done = 0; done < entries.Length;)
        {
            ReadOnlySpan<int> rows = entries[done..];
            ReadOnlySpan<int> values = buckets.Slice(done, rows.Length);
            done += _width switch
            {
                1 => Add<byte>(rows, values),
                2 => Add<ushort>(rows, values),
                _ => Add<uint>(rows, values),
            };
        }
    }

    /// <summary>
    /// Counts the rows' values in windows of counts of <typeparamref name="T"/>: how many, every row's or those up to the
    /// first whose count passed the type's greatest, which the counts were widened for.
    /// </summary>
    private int Add<T>(ReadOnlySpan<int> entries, ReadOnlySpan<int> buckets)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        Span<Window> windows = _windows;
        Span<T> dense = Counts<T>();
        for (int i = 0; i < entries.Length; i++)
        {
            // The sign spread over the word: the complement of a negative value's bucket, and its window past the positive one.
            int bucket = buckets[i];
            int sign = bucket >> 31;
            Window window = windows[(2 * entries[i]) - sign];
            uint at = (uint)((bucket ^ sign) - window.Base);
            if (at < (uint)window.Length)
            {
                if (++dense[window.At + (int)at] == T.Zero)
                {
                    Pass<T>(entries[i], bucket, window.At + (int)at);
                    if (typeof(T) != typeof(uint))
                    {
                        return i + 1;
                    }
                }
            }
            else if (bucket != NoValue)
            {
                // A bucket new to its window, whose count is one: the counts stay as wide as they are.
                Reach(entries[i], bucket);
                dense = Counts<T>();
            }
        }

        return entries.Length;
    }

    /// <summary>
    /// Counts whole the value whose count at <paramref name="at"/> passed the greatest <typeparamref name="T"/> and is nought:
    /// in the counts made wider, or past 32 bits in the table apart.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Pass<T>(int entry, int bucket, int at)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        if (typeof(T) == typeof(uint))
        {
            Count(Key(entry, bucket >> 31, bucket ^ (bucket >> 31)), 1L << 32);
            return;
        }

        Widen();
        Set(at, uint.CreateTruncating(T.MaxValue) + 1);
    }

    /// <summary>The windows' counts, each a <typeparamref name="T"/>, as wide as they are held.</summary>
    private Span<T> Counts<T>()
        where T : unmanaged => MemoryMarshal.Cast<byte, T>(_dense.AsSpan());

    /// <summary>The count at <paramref name="at"/>.</summary>
    private uint Get(int at) => _width switch
    {
        1 => _dense[at],
        2 => Counts<ushort>()[at],
        _ => Counts<uint>()[at],
    };

    /// <summary>Writes <paramref name="count"/> at <paramref name="at"/>, the counts widened until it fits them.</summary>
    private void Set(int at, uint count)
    {
        while (_width < sizeof(uint) && count >> (8 * _width) != 0)
        {
            Widen();
        }

        switch (_width)
        {
            case 1:
                _dense[at] = (byte)count;
                break;
            case 2:
                Counts<ushort>()[at] = (ushort)count;
                break;
            default:
                Counts<uint>()[at] = count;
                break;
        }
    }

    /// <summary>A block of zeros of the account's.</summary>
    private Block<T> Cleared<T>(int length)
        where T : unmanaged
    {
        Block<T> block = Blocks.Rent<T>(_account, length);
        block.AsSpan().Clear();
        return block;
    }

    /// <summary>Makes every count twice as wide.</summary>
    private void Widen()
    {
        Block<byte> narrow = _dense;
        _dense = Cleared<byte>(checked(2 * narrow.Length));
        if (_width == 1)
        {
            Widen(narrow.AsSpan(0, _denseUsed), Counts<ushort>());
        }
        else
        {
            Widen(MemoryMarshal.Cast<byte, ushort>(narrow.AsSpan())[.._denseUsed], Counts<uint>());
        }

        _width *= 2;
        Blocks.Return(_account, narrow);
    }

    private static void Widen(ReadOnlySpan<byte> from, Span<ushort> into)
    {
        int at = 0;
        for (; Vector256.IsHardwareAccelerated && at <= from.Length - Vector256<byte>.Count; at += Vector256<byte>.Count)
        {
            (Vector256<ushort> lower, Vector256<ushort> upper) = Vector256.Widen(Vector256.Create(from[at..]));
            lower.CopyTo(into[at..]);
            upper.CopyTo(into[(at + Vector256<ushort>.Count)..]);
        }

        for (; at < from.Length; at++)
        {
            into[at] = from[at];
        }
    }

    private static void Widen(ReadOnlySpan<ushort> from, Span<uint> into)
    {
        int at = 0;
        for (; Vector256.IsHardwareAccelerated && at <= from.Length - Vector256<ushort>.Count; at += Vector256<ushort>.Count)
        {
            (Vector256<uint> lower, Vector256<uint> upper) = Vector256.Widen(Vector256.Create(from[at..]));
            lower.CopyTo(into[at..]);
            upper.CopyTo(into[(at + Vector256<uint>.Count)..]);
        }

        for (; at < from.Length; at++)
        {
            into[at] = from[at];
        }
    }

    /// <summary>Counts a value its entry's window does not hold: a zero, a NaN, or one the window grows for or that lies out of its reach.</summary>
    /// <remarks>Never inlined, as <see cref="Pass{T}"/>: a loop over the rows that held them spilled its registers at every row.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Reach(int entry, int bucket)
    {
        ref long zeros = ref _zeros[entry];
        zeros += zeros == 0 ? 1 : 0;
        if (bucket == Zero)
        {
            zeros++;
        }
        else if (bucket != NotANumber)
        {
            Add(entry, bucket >> 31, bucket ^ (bucket >> 31), 1);
        }
    }

    /// <summary>Adds <paramref name="count"/> to the bucket <paramref name="index"/> of the entry's values of that sign, 0 or -1, its window grown to hold it if it can.</summary>
    private void Add(int entry, int sign, int index, uint count)
    {
        ref Window window = ref _windows[(2 * entry) - sign];
        if ((uint)(index - window.Base) >= (uint)window.Length && !Grow(ref window, index))
        {
            Count(Key(entry, sign, index), count);
            return;
        }

        int at = window.At + index - window.Base;
        uint sum = Get(at) + count;
        if (sum < count)
        {
            Count(Key(entry, sign, index), 1L << 32);
        }

        Set(at, sum);
    }

    /// <summary>
    /// Makes <paramref name="window"/> again to hold bucket <paramref name="index"/> too, twice as long at least, with room
    /// on both sides; false when it would pass <see cref="MostBuckets"/>.
    /// </summary>
    private bool Grow(ref Window window, int index)
    {
        int first = window.Length == 0 ? index : Math.Min(index, window.Base);
        int past = window.Length == 0 ? index + 1 : Math.Max(index + 1, window.Base + window.Length);
        if (past - first > MostBuckets)
        {
            return false;
        }

        int length = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(past - first, FirstBuckets));
        if ((long)(_denseUsed + length) * _width > _dense.Length)
        {
            Blocks.Resize(_account, ref _dense, Blocks.Grown(checked((_denseUsed + length) * _width), _dense.Length));
        }

        Window grown = new Window(_denseUsed, Math.Max(0, first - ((length - (past - first)) / 2)), length);
        _denseUsed += length;
        if (window.Length > 0)
        {
            _dense.AsSpan(window.At * _width, window.Length * _width).CopyTo(_dense.AsSpan((grown.At + window.Base - grown.Base) * _width));
        }

        window = grown;
        return true;
    }

    private static long Key(int entry, int sign, int index) => ((long)entry << 32) | (sign == 0 ? Positive : 0) | (uint)index;

    /// <summary>
    /// Moves every entry's sketch onto entry <paramref name="to"/>[its entry], merging the sketches of the entries that move
    /// onto the same one as <see cref="QuantileSketch.Merge"/> does: the entries renumbered, those of the values left out
    /// one. An entry moves onto one no later than itself.
    /// </summary>
    internal void Remap(ReadOnlySpan<int> to)
    {
        if (_held > 0)
        {
            Block<long> keys = _keys;
            Block<long> counts = _counts;
            _keys = Blocks.Rent<long>(_account, keys.Length);
            _keys.Fill(Free);
            _counts = Blocks.Rent<long>(_account, counts.Length);
            _held = 0;
            for (int slot = 0; slot < keys.Length; slot++)
            {
                if (keys[slot] != Free)
                {
                    Count(((long)to[(int)(keys[slot] >> 32)] << 32) | (keys[slot] & uint.MaxValue), counts[slot]);
                }
            }

            Blocks.Return(_account, keys);
            Blocks.Return(_account, counts);
        }

        // The window of the first entry to move onto one is taken as it is, and the others' counts added to it. An entry moves
        // onto one no later than itself, whose own windows have moved by then.
        for (int entry = 0; entry < to.Length && entry < _zeros.Length; entry++)
        {
            for (int sign = 0; sign >= -1 && to[entry] != entry; sign--)
            {
                Window window = _windows[(2 * entry) - sign];
                _windows[(2 * entry) - sign] = default;
                ref Window into = ref _windows[(2 * to[entry]) - sign];
                if (into.Length == 0)
                {
                    into = window;
                    continue;
                }

                for (int at = 0; at < window.Length; at++)
                {
                    if (Get(window.At + at) is uint count and > 0)
                    {
                        Add(to[entry], sign, window.Base + at, count);
                    }
                }
            }
        }

        Block<long> zeros = _zeros;
        _zeros = Cleared<long>(zeros.Length);
        for (int entry = 0; entry < zeros.Length && entry < to.Length; entry++)
        {
            if (zeros[entry] > 0)
            {
                ref long into = ref _zeros[to[entry]];
                into = into == 0 ? zeros[entry] : into + zeros[entry] - 1;
            }
        }

        Blocks.Return(_account, zeros);
    }

    /// <summary>
    /// Readies the sketches for <see cref="Encoded"/>: they take no value after. The windows are read as they lie, unless a
    /// bucket lies out of one's reach: every bucket is then put in the table, and in order, entry by entry.
    /// </summary>
    internal void Seal(int entries, MemoryAccount account)
    {
        // The same bytes counted, and what is left to take is little.
        _account = account;
        if (_held == 0)
        {
            return;
        }

        for (int w = 0; w < _windows.Length; w++)
        {
            Window window = _windows[w];
            for (int at = 0; at < window.Length; at++)
            {
                if (Get(window.At + at) is uint count and > 0)
                {
                    Count(Key(w >> 1, -(w & 1), window.Base + at), count);
                }
            }
        }

        Span<long> keys = _keys;
        Span<long> counts = _counts;
        int held = 0;
        for (int slot = 0; slot < keys.Length; slot++)
        {
            if (keys[slot] != Free)
            {
                keys[held] = keys[slot];
                counts[held] = counts[slot];
                held++;
            }
        }

        keys[..held].Sort(counts[..held]);
        Blocks.Ensure(_account, ref _starts, Blocks.Grown(entries + 1, 0));
        Span<int> starts = _starts;
        for (int entry = 0, at = 0; entry <= entries; entry++)
        {
            while (at < held && (int)(keys[at] >> 32) < entry)
            {
                at++;
            }

            starts[entry] = at;
        }

        _held = held;
    }

    /// <summary>The bytes of entry <paramref name="entry"/>'s sketch, once sealed, as <see cref="QuantileSketch.Encode"/> writes them; null for an entry no value reached.</summary>
    internal byte[]? Encoded(int entry)
    {
        if (entry >= _zeros.Length || _zeros[entry] == 0)
        {
            return null;
        }

        if (_held == 0)
        {
            Window negative = _windows[(2 * entry) + 1];
            Window above = _windows[2 * entry];
            long zeros = _zeros[entry] - 1;
            return _width switch
            {
                1 => Windowed<byte>(negative, above, zeros),
                2 => Windowed<ushort>(negative, above, zeros),
                _ => Windowed<uint>(negative, above, zeros),
            };
        }

        int from = _starts[entry];
        int to = _starts[entry + 1];
        int positive = from;
        while (positive < to && (_keys[positive] & Positive) == 0)
        {
            positive++;
        }

        Span<byte> into = Head(to - from, _zeros[entry] - 1, out int at);
        at += Store(into[at..], from, positive);
        at += Store(into[at..], positive, to);
        return into[..at].ToArray();
    }

    /// <summary>The bytes of the sketch of an entry whose every bucket lies in its windows.</summary>
    private byte[] Windowed<T>(Window negative, Window positive, long zeros)
        where T : unmanaged, IBinaryInteger<T>
    {
        ReadOnlySpan<T> below = Counts<T>().Slice(negative.At, negative.Length);
        ReadOnlySpan<T> above = Counts<T>().Slice(positive.At, positive.Length);
        int buckets = below.Length - below.Count(T.Zero);
        int others = above.Length - above.Count(T.Zero);
        Span<byte> into = Head(buckets + others, zeros, out int at);
        at += Store(into[at..], below, negative.Base, buckets);
        at += Store(into[at..], above, positive.Base, others);
        return into[..at].ToArray();
    }

    /// <summary>Room for a sketch of <paramref name="buckets"/> buckets, its grid and its zeros written: where the rest goes from.</summary>
    private Span<byte> Head(int buckets, long zeros, out int at)
    {
        int most = (4 + (2 * buckets)) * QuantileSketch.MaxVarint;
        if (_encoded.Length < most)
        {
            Blocks.Ensure(_account, ref _encoded, Blocks.Grown(most, _encoded.Length));
        }

        Span<byte> into = _encoded;
        at = QuantileSketch.Varint(into, (ulong)bits);
        at += QuantileSketch.Varint(into[at..], (ulong)zeros);
        return into;
    }

    /// <summary>Writes a window's buckets, those of a count, as a store of the sketch, as <see cref="Store(Span{byte}, int, int)"/> does.</summary>
    private static int Store<T>(Span<byte> into, ReadOnlySpan<T> window, int first, int buckets)
        where T : unmanaged, IBinaryInteger<T>
    {
        int at = QuantileSketch.Varint(into, (ulong)buckets);
        int previous = 0;
        for (int i = 0; i < window.Length; i++)
        {
            if (window[i] != T.Zero)
            {
                at += QuantileSketch.Varint(into[at..], (ulong)(first + i - previous));
                at += QuantileSketch.Varint(into[at..], ulong.CreateTruncating(window[i]));
                previous = first + i;
            }
        }

        return at;
    }

    /// <summary>Writes the buckets <c>[from, to)</c> as a store of the sketch: their count, then each one's index, the gap from the one before, and its count.</summary>
    private int Store(Span<byte> into, int from, int to)
    {
        int at = QuantileSketch.Varint(into, (ulong)(to - from));
        int previous = 0;
        for (int i = from; i < to; i++)
        {
            int index = (int)(_keys[i] & int.MaxValue);
            at += QuantileSketch.Varint(into[at..], (ulong)(index - previous));
            at += QuantileSketch.Varint(into[at..], (ulong)_counts[i]);
            previous = index;
        }

        return at;
    }

    /// <summary>Adds <paramref name="count"/> to the bucket of <paramref name="key"/>, a new one at 0.</summary>
    private void Count(long key, long count)
    {
        if (2 * (_held + 1) > _keys.Length)
        {
            Rehash(Math.Max(FirstSlots, 2 * _keys.Length));
        }

        Span<long> keys = _keys;
        int mask = keys.Length - 1;
        int slot = (int)(((ulong)key * 0x9E3779B97F4A7C15UL) >> (64 - _hashBits));
        while (true)
        {
            long held = keys[slot];
            if (held == key)
            {
                _counts[slot] += count;
                return;
            }

            if (held == Free)
            {
                keys[slot] = key;
                _counts[slot] = count;
                _held++;
                return;
            }

            slot = (slot + 1) & mask;
        }
    }

    /// <summary>The table grown to <paramref name="slots"/> slots, a power of two, its buckets placed again.</summary>
    private void Rehash(int slots)
    {
        Block<long> keys = _keys;
        Block<long> counts = _counts;
        _keys = Blocks.Rent<long>(_account, slots);
        _keys.Fill(Free);
        _counts = Blocks.Rent<long>(_account, slots);
        _hashBits = BitOperations.Log2((uint)slots);
        _held = 0;
        for (int slot = 0; slot < keys.Length; slot++)
        {
            if (keys[slot] != Free)
            {
                Count(keys[slot], counts[slot]);
            }
        }

        Blocks.Return(_account, keys);
        Blocks.Return(_account, counts);
    }

    /// <summary>Every block back to the pool, once: the sketches are not used again.</summary>
    public void Dispose()
    {
        Blocks.Return(_account, _windows);
        Blocks.Return(_account, _dense);
        Blocks.Return(_account, _keys);
        Blocks.Return(_account, _counts);
        Blocks.Return(_account, _zeros);
        Blocks.Return(_account, _starts);
        Blocks.Return(_account, _encoded);
        _windows = default;
        _dense = default;
        _denseUsed = 0;
        _width = 1;
        _keys = default;
        _counts = default;
        _zeros = default;
        _starts = default;
        _encoded = default;
        _held = 0;
    }
}
