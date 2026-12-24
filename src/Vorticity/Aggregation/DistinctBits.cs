using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Buffers;

namespace Vorticity.Aggregating;

/// <summary>
/// The (group, value) pairs of a distinct count of integers that lie close together, a bit each: a row of bits a group, all
/// over the same span of values, a power of two of them. A pair is found, or added, in one read of its word, where a table
/// of pairs hashes it and reads a tag, a slot's number and the pair, 22 bytes and up for each it holds.
/// </summary>
/// <remarks>
/// The bits cost as much whether their pairs were met or not: they are taken while they weigh less than the table of the
/// pairs met would (<see cref="TryCover"/>), and the caller, refused, goes on with such a table. A span grows as the values
/// met do, by doubling, the room put on the side they come from, or on both.
/// </remarks>
internal sealed class DistinctBits(TableArrays account)
{
    /// <summary>The bits of a word's index.</summary>
    private const int WordBits = 6;

    /// <summary>The bytes the bits may take before the pairs met weigh as much: a megabyte, half a core's private cache.</summary>
    private const long Unearned = 1 << 20;

    /// <summary>The bytes the rows read allow, each, up to <see cref="Unearned"/>: a query of a thousand rows clears 16 KiB, not a megabyte.</summary>
    private const long PerRow = 16;

    /// <summary>The greatest magnitude of a value the bits take: a span's ends never overflow.</summary>
    private const long Reach = 1L << 62;

    /// <summary>The most bytes of a block.</summary>
    private const long MostBytes = 1L << 30;

    // A row of bits a group, one after the other: 2^_shift values from _low, whole words.
    private Block<ulong> _words;
    private int _groups;
    private int _shift = WordBits;
    private long _low;

    // The least and the greatest value asked for since the bits held none.
    private long _least = long.MaxValue;
    private long _most = long.MinValue;

    // Whether the span grew toward the lesser values, and toward the greater ones.
    private bool _grewDown;
    private bool _grewUp;

    /// <summary>The pairs held.</summary>
    internal long Count { get; private set; }

    /// <summary>The bytes of the words.</summary>
    internal long Footprint => (long)_words.Length * sizeof(ulong);

    /// <summary>The words of a group's row.</summary>
    internal int Stride => 1 << (_shift - WordBits);

    /// <summary>The value of the first bit of every row, a multiple of 64.</summary>
    internal long Low => _low;

    /// <summary>The least value held, or asked for (<see cref="TryCover"/>).</summary>
    internal long Least => _least;

    /// <summary>The greatest value held, or asked for (<see cref="TryCover"/>).</summary>
    internal long Most => _most;

    /// <summary>The bytes a query that read <paramref name="rows"/> rows may give bits that <paramref name="earned"/> bytes of pairs do not justify yet.</summary>
    internal static long Allowed(long rows, long earned) => Math.Max(earned, Math.Min(Unearned, PerRow * rows));

    /// <summary>The bytes of the bits of <paramref name="groups"/> groups over the values from <paramref name="least"/> to <paramref name="most"/>; the greatest number when no block holds them.</summary>
    internal static long BytesFor(int groups, long least, long most)
    {
        if (least < -Reach || most > Reach)
        {
            return long.MaxValue;
        }

        int shift = ShiftFor(least, most);
        long bytes = shift > 33 ? long.MaxValue : (long)groups << (shift - 3);
        return bytes > MostBytes ? long.MaxValue : bytes;
    }

    /// <summary>
    /// Makes room for <paramref name="groups"/> groups and the values from <paramref name="least"/> to
    /// <paramref name="most"/>, in <paramref name="allowed"/> bytes at most when it takes more than it has; whether it did,
    /// the bits as they were when not.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryCover(int groups, long least, long most, long allowed)
    {
        ulong span = 1UL << _shift;
        if (groups <= _groups && (ulong)(least - _low) < span && (ulong)(most - _low) < span)
        {
            _least = Math.Min(_least, least);
            _most = Math.Max(_most, most);
            return true;
        }

        return Place(groups, least, most, allowed);
    }

    /// <summary>Adds the pairs (<c>groups[i]</c>, <c>values[i]</c>), each covered (<see cref="TryCover"/>); each new one counted at its group in <paramref name="counts"/>.</summary>
    internal void Add<TValue>(ReadOnlySpan<int> groups, ReadOnlySpan<TValue> values, Span<long> counts)
        where TValue : unmanaged
    {
        Span<ulong> words = _words.AsSpan();
        int shift = _shift - WordBits;
        long low = _low;
        long added = 0;
        groups = groups[..values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            ulong offset = (ulong)(IntegerValues.AsLong(values[i]) - low);
            int group = groups[i];
            ref ulong word = ref words[(group << shift) + (int)(offset >> WordBits)];
            ulong bit = 1UL << (int)offset;
            if ((word & bit) == 0)
            {
                word |= bit;
                counts[group]++;
                added++;
            }
        }

        Count += added;
    }

    /// <summary>Adds <paramref name="values"/>, each covered, to <paramref name="group"/>; the pairs that were new.</summary>
    internal long Add<TValue>(int group, ReadOnlySpan<TValue> values)
        where TValue : unmanaged
    {
        Span<ulong> row = Row(group);
        long low = _low;
        long added = 0;
        foreach (TValue value in values)
        {
            ulong offset = (ulong)(IntegerValues.AsLong(value) - low);
            ref ulong word = ref row[(int)(offset >> WordBits)];
            ulong seen = word;
            word = seen | (1UL << (int)offset);
            added += (long)(~(seen >> (int)offset) & 1);
        }

        Count += added;
        return added;
    }

    /// <summary>Adds the pair (<paramref name="group"/>, <paramref name="value"/>), covered; whether it was new.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Add(int group, long value)
    {
        ulong offset = (ulong)(value - _low);
        ref ulong word = ref _words[(group << (_shift - WordBits)) + (int)(offset >> WordBits)];
        ulong bit = 1UL << (int)offset;
        if ((word & bit) != 0)
        {
            return false;
        }

        word |= bit;
        Count++;
        return true;
    }

    /// <summary>Adds the pairs of group <paramref name="from"/> of <paramref name="other"/>, whose values are covered here, to group <paramref name="into"/>; those that were new.</summary>
    internal long AddRow(DistinctBits other, int from, int into)
    {
        if (from >= other._groups)
        {
            return 0;
        }

        ReadOnlySpan<ulong> theirs = other.Row(from, _low, Stride, out int first);
        Span<ulong> row = Row(into)[first..];
        long added = 0;
        for (int w = 0; w < theirs.Length; w++)
        {
            ulong word = theirs[w];
            added += BitOperations.PopCount(word & ~row[w]);
            row[w] |= word;
        }

        Count += added;
        return added;
    }

    /// <summary>
    /// The values that one at least of <paramref name="lanes"/> holds for its group <paramref name="rows"/>, -1 for one that
    /// has none, among the <paramref name="words"/> words of values from <paramref name="low"/>.
    /// </summary>
    internal static long CountOfAny(ReadOnlySpan<DistinctBits> lanes, ReadOnlySpan<int> rows, long low, long words)
    {
        const int Block = 256;
        Span<ulong> any = stackalloc ulong[Block];
        long count = 0;
        for (long at = 0; at < words; at += Block)
        {
            int length = (int)Math.Min(Block, words - at);
            Span<ulong> block = any[..length];
            block.Clear();
            for (int p = 0; p < lanes.Length; p++)
            {
                if (rows[p] < 0 || rows[p] >= lanes[p]._groups)
                {
                    continue;
                }

                ReadOnlySpan<ulong> theirs = lanes[p].Row(rows[p], low + (at << WordBits), length, out int first);
                Span<ulong> into = block[first..];
                for (int w = 0; w < theirs.Length; w++)
                {
                    into[w] |= theirs[w];
                }
            }

            foreach (ulong word in block)
            {
                count += BitOperations.PopCount(word);
            }
        }

        return count;
    }

    /// <summary>The words of every group, one row after the other.</summary>
    internal ReadOnlySpan<ulong> Words => _words.AsSpan();

    /// <summary>The words of <paramref name="group"/>, whose bits are the values from <see cref="Low"/>.</summary>
    internal Span<ulong> Row(int group) => group < _groups ? _words.AsSpan(group << (_shift - WordBits), Stride) : default;

    /// <summary>
    /// The words of <paramref name="group"/> that lie among the <paramref name="words"/> words of values from
    /// <paramref name="low"/>, a multiple of 64, the first of them word <paramref name="first"/> of those.
    /// </summary>
    private ReadOnlySpan<ulong> Row(int group, long low, int words, out int first)
    {
        long from = Math.Max(low, _low);
        long end = Math.Min(low + ((long)words << WordBits), _low + (1L << _shift));
        if (from >= end)
        {
            first = 0;
            return default;
        }

        first = (int)((from - low) >> WordBits);
        return Row(group).Slice((int)((from - _low) >> WordBits), (int)((end - from) >> WordBits));
    }

    /// <summary>
    /// Keeps the pairs of <paramref name="groups"/> alone, group <c>groups[i]</c> becoming group <c>i</c>, the span narrowed
    /// to their values at the next growth. <paramref name="groups"/> ascend.
    /// </summary>
    internal void Keep(ReadOnlySpan<int> groups)
    {
        int stride = Stride;
        int first = int.MaxValue;
        int last = -1;
        long count = 0;
        int kept = 0;
        for (; kept < groups.Length; kept++)
        {
            Span<ulong> row = Row(groups[kept]);
            if (row.IsEmpty)
            {
                // A group that came after the bits last grew: no pair of it, nor of those after it, yet.
                break;
            }

            for (int w = 0; w < stride; w++)
            {
                if (row[w] != 0)
                {
                    count += BitOperations.PopCount(row[w]);
                    first = Math.Min(first, w);
                    last = Math.Max(last, w);
                }
            }

            if (groups[kept] != kept)
            {
                row.CopyTo(Row(kept));
            }
        }

        _words.AsSpan(kept << (_shift - WordBits)).Clear();
        Count = count;
        _least = last < 0 ? long.MaxValue : _low + ((long)first << WordBits);
        _most = last < 0 ? long.MinValue : _low + ((long)last << WordBits) + 63;
    }

    /// <summary>
    /// Every value <c>v</c> held, of a span that starts at 0, become <c>numbers[v]</c>, each lesser than or equal to <c>v</c>
    /// and no two alike: a row at a time, read from <paramref name="row"/>, a copy of it.
    /// </summary>
    internal void Renumber(ReadOnlySpan<int> numbers, Span<ulong> row)
    {
        Debug.Assert(_low == 0, "The values are numbers from 0.");
        long most = long.MinValue;
        for (int group = 0; group < _groups; group++)
        {
            Span<ulong> words = Row(group);
            words.CopyTo(row);
            words.Clear();
            for (int w = 0; w < row.Length; w++)
            {
                for (ulong word = row[w]; word != 0; word &= word - 1)
                {
                    int number = numbers[(w << WordBits) + BitOperations.TrailingZeroCount(word)];
                    most = Math.Max(most, number);
                    words[number >> WordBits] |= 1UL << number;
                }
            }
        }

        _least = Count > 0 ? 0 : long.MaxValue;
        _most = most;
    }

    /// <summary>Forgets every pair, the words kept.</summary>
    internal void Clear()
    {
        _words.Clear();
        Count = 0;
        _least = long.MaxValue;
        _most = long.MinValue;
        _grewDown = false;
        _grewUp = false;
    }

    /// <summary>The words back to the account, the pairs let go.</summary>
    internal void Release()
    {
        account.Return(_words);
        _words = default;
        _groups = 0;
        Clear();
    }

    /// <summary>
    /// The bytes of the block the bits would take for <paramref name="groups"/> groups and the values from
    /// <paramref name="least"/> to <paramref name="most"/> too, none when the first is the greater, and half as many when both
    /// grow, one after the other; 0 when they have them.
    /// </summary>
    internal long GrowthFor(int groups, long least, long most)
    {
        least = Math.Min(least, _least);
        most = Math.Max(most, _most);
        bool covered = Count == 0 && least > most;
        covered |= least >= _low && (ulong)(most - _low) >> _shift == 0;
        long bytes = covered && groups <= _groups ? 0 : covered ? (long)Grown(groups) << (_shift - 3) : BytesFor(Grown(groups), least, most);
        return covered || groups <= _groups || bytes == long.MaxValue ? bytes : bytes + (bytes / 2);
    }

    /// <summary>The rows of bits made for <paramref name="groups"/> groups: twice those there were at least, so that groups that come a few at a time are not each a copy.</summary>
    private int Grown(int groups) => groups <= _groups ? _groups : (int)Math.Max(groups, Math.Min(2L * _groups, int.MaxValue));

    /// <summary>The bits of a value's place in a row over the values from <paramref name="least"/> to <paramref name="most"/>, whole words of them.</summary>
    private static int ShiftFor(long least, long most) =>
        Math.Max(WordBits, 64 - BitOperations.LeadingZeroCount((ulong)((most | 63) - (least & ~63L))));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Place(int groups, long least, long most, long allowed)
    {
        least = Math.Min(least, _least);
        most = Math.Max(most, _most);
        if (BytesFor(1, least, most) > allowed)
        {
            return false;
        }

        // The room past the values met goes where they went. Values that go both ways ask twice the span, half of the room
        // on each side: with none to spare, a span that widened by a batch's values was moved whole at each batch.
        bool down = Count > 0 && (_grewDown || least < _low);
        bool up = Count > 0 && (_grewUp || (most > _low && (ulong)(most - _low) >> _shift != 0));
        int shift = ShiftFor(least, most) + (down && up ? 1 : 0);
        long room = (1L << shift) - ((most | 63) + 1 - (least & ~63L));
        long low = (least & ~63L) - (!down ? 0 : up ? (room >> 1) & ~63L : room);
        int rows = Grown(groups);
        if (((long)rows << (shift - 3)) > allowed && ((long)(rows = Math.Max(groups, _groups)) << (shift - 3)) > allowed)
        {
            return false;
        }

        _grewDown = down;
        _grewUp = up;
        int stride = 1 << (shift - WordBits);
        Block<ulong> words = account.Rent<ulong>(checked(rows * stride), zeroed: true);
        if (Count > 0)
        {
            for (int group = 0; group < _groups; group++)
            {
                ReadOnlySpan<ulong> row = Row(group, low, stride, out int first);
                row.CopyTo(words.AsSpan((group * stride) + first, row.Length));
            }
        }

        account.Return(_words);
        _words = words;
        _groups = rows;
        _shift = shift;
        _low = low;
        _least = least;
        _most = most;
        return true;
    }
}

/// <summary>The integers of 8 to 64 bits read alike, as 64: a <see cref="ulong"/> as the bits it lies in.</summary>
internal static class IntegerValues
{
    /// <summary>Whether <typeparamref name="TValue"/> is an integer of at most 64 bits.</summary>
    internal static bool Are<TValue>()
        where TValue : unmanaged =>
        typeof(TValue) == typeof(long) || typeof(TValue) == typeof(int) || typeof(TValue) == typeof(short) || typeof(TValue) == typeof(sbyte)
        || typeof(TValue) == typeof(ulong) || typeof(TValue) == typeof(uint) || typeof(TValue) == typeof(ushort) || typeof(TValue) == typeof(byte);

    /// <summary><paramref name="value"/>, an integer, on 64 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long AsLong<TValue>(TValue value)
        where TValue : unmanaged =>
        typeof(TValue) == typeof(long) || typeof(TValue) == typeof(ulong) ? Unsafe.BitCast<TValue, long>(value)
        : typeof(TValue) == typeof(int) ? Unsafe.BitCast<TValue, int>(value)
        : typeof(TValue) == typeof(uint) ? Unsafe.BitCast<TValue, uint>(value)
        : typeof(TValue) == typeof(short) ? Unsafe.BitCast<TValue, short>(value)
        : typeof(TValue) == typeof(ushort) ? Unsafe.BitCast<TValue, ushort>(value)
        : typeof(TValue) == typeof(sbyte) ? Unsafe.BitCast<TValue, sbyte>(value)
        : Unsafe.BitCast<TValue, byte>(value);

    /// <summary>The value <see cref="AsLong{TValue}"/> made <paramref name="value"/> of.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static TValue Of<TValue>(long value)
        where TValue : unmanaged =>
        Unsafe.SizeOf<TValue>() switch
        {
            1 => Unsafe.BitCast<byte, TValue>((byte)value),
            2 => Unsafe.BitCast<ushort, TValue>((ushort)value),
            4 => Unsafe.BitCast<uint, TValue>((uint)value),
            _ => Unsafe.BitCast<long, TValue>(value),
        };

    /// <summary>The least and the greatest of <paramref name="values"/>, one at least, on 64 bits.</summary>
    internal static (long Least, long Most) Extremes<TValue>(ReadOnlySpan<TValue> values)
        where TValue : unmanaged =>
        typeof(TValue) == typeof(long) || typeof(TValue) == typeof(ulong) ? Of(MemoryMarshal.Cast<TValue, long>(values))
        : typeof(TValue) == typeof(int) ? Of(MemoryMarshal.Cast<TValue, int>(values))
        : typeof(TValue) == typeof(uint) ? Of(MemoryMarshal.Cast<TValue, uint>(values))
        : typeof(TValue) == typeof(short) ? Of(MemoryMarshal.Cast<TValue, short>(values))
        : typeof(TValue) == typeof(ushort) ? Of(MemoryMarshal.Cast<TValue, ushort>(values))
        : typeof(TValue) == typeof(sbyte) ? Of(MemoryMarshal.Cast<TValue, sbyte>(values))
        : Of(MemoryMarshal.Cast<TValue, byte>(values));

    private static (long Least, long Most) Of<T>(ReadOnlySpan<T> values)
        where T : unmanaged, INumber<T>
    {
        ref T first = ref MemoryMarshal.GetReference(values);
        T least = values[0];
        T most = least;
        int i = 0;
        if (Vector.IsHardwareAccelerated && values.Length >= 2 * Vector<T>.Count)
        {
            // Two vectors a step into two minimums and two maximums, so that no compare waits for the one before.
            int lanes = Vector<T>.Count;
            Vector<T> low = Vector.LoadUnsafe(ref first);
            Vector<T> high = low;
            Vector<T> low1 = Vector.LoadUnsafe(ref first, (nuint)lanes);
            Vector<T> high1 = low1;
            for (i = 2 * lanes; i <= values.Length - (2 * lanes); i += 2 * lanes)
            {
                Vector<T> a = Vector.LoadUnsafe(ref first, (nuint)i);
                Vector<T> b = Vector.LoadUnsafe(ref first, (nuint)(i + lanes));
                low = Vector.Min(low, a);
                high = Vector.Max(high, a);
                low1 = Vector.Min(low1, b);
                high1 = Vector.Max(high1, b);
            }

            low = Vector.Min(low, low1);
            high = Vector.Max(high, high1);
            for (int lane = 0; lane < lanes; lane++)
            {
                least = T.Min(least, low[lane]);
                most = T.Max(most, high[lane]);
            }
        }

        for (; i < values.Length; i++)
        {
            least = T.Min(least, values[i]);
            most = T.Max(most, values[i]);
        }

        return (AsLong(least), AsLong(most));
    }
}
