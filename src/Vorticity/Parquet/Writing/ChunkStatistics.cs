using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Numerics;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Parquet.Geospatial;
using Vorticity.Parquet.Metadata;
using Vorticity.Writing;

namespace Vorticity.Parquet.Writing;

/// <summary>
/// A page's statistics, as the page index holds them: its bounds empty when it holds no value, both in the chunk's one
/// array of its pages' bounds, its least from <paramref name="MinAt"/> then its greatest, rather than two arrays a page
/// kept until the page index is written.
/// </summary>
internal readonly record struct PageStatistics(bool NullPage, long Nulls, byte[] Bounds, int MinAt, int MinLength, int MaxLength)
{
    /// <summary>The page's least value, as the page index holds it.</summary>
    internal ReadOnlySpan<byte> Min => Bounds.AsSpan(MinAt, MinLength);

    /// <summary>The page's greatest value, as the page index holds it.</summary>
    internal ReadOnlySpan<byte> Max => Bounds.AsSpan(MinAt + MinLength, MaxLength);
}

/// <summary>A closed chunk's statistics: its bounds as PLAIN bytes without a length, its counts, and its pages'.</summary>
internal sealed record WrittenStatistics(
    bool HasBounds,
    byte[] Min,
    byte[] Max,
    bool MinExact,
    bool MaxExact,
    long Nulls,
    bool CountsNans,
    long Nans,
    PageStatistics[] Pages,
    BoundaryOrder Order,
    GeospatialStatistics? Geospatial = null)
{
    /// <summary>Whether the chunk's pages are bounded, so that a column index is written for it.</summary>
    internal bool Indexed => HasBounds || Pages.Length > 0 && Array.TrueForAll(Pages, page => page.NullPage);
}

/// <summary>
/// A column chunk's statistics, gathered a page at a time from the page's PLAIN values before any
/// other encoding: each page's bounds and counts, which the page index holds, merged into the
/// chunk's, which its metadata holds.
/// </summary>
/// <remarks>
/// <para>
/// A bound is compared in its domain's order: integers as their sign says, floats in IEEE 754's
/// total order from their non-NaN values alone, which the standard recommends and whose NaN count
/// is then written, booleans false first, byte arrays as unsigned bytes, a fixed-length decimal as
/// signed big-endian.
/// </para>
/// <para>
/// A byte array's bound past <see cref="BoundBytes"/> bytes is cut, and marked not exact: a lower
/// bound to its prefix, an upper bound to its prefix with its last unit raised, so that both still
/// bound. A text's are cut at a code point, its upper bound's last code point raised past the
/// surrogates, so that both stay UTF-8; a bound that cannot be raised is written whole.
/// </para>
/// </remarks>
[SkipLocalsInit]
internal sealed class ChunkStatistics(WriteColumn column)
{
    /// <summary>The longest byte array bound written whole.</summary>
    internal const int BoundBytes = 64;

    private readonly StatisticsDomain _domain = column.Domain;
    private readonly LogicalTypeKind _geospatial = column.Geospatial;
    private readonly WkbBounds? _box = column.Geospatial == LogicalTypeKind.None ? null : new WkbBounds();
    private readonly int _width = column.ValueWidth;
    private readonly List<(bool NullPage, long Nulls, int At, int MinLength, int MaxLength)> _pages = [];

    /// <summary>The chunk's pages' bounds, each page's least then its greatest, made one array as the chunk closes.</summary>
    private readonly ArrayBufferWriter<byte> _bounds = new();

    // The chunk's least and greatest, where they lie in _bounds.
    private int _minAt;
    private int _minLength;
    private int _maxAt;
    private int _maxLength;
    private bool _minExact;
    private bool _maxExact;
    private bool _bounded;
    private long _nulls;
    private long _nans;

    private bool CountsNans => _domain is StatisticsDomain.Float32 or StatisticsDomain.Float64 or StatisticsDomain.Float16;

    /// <summary>
    /// Whether a page's bounds and counts are those of its distinct values: byte arrays, whose order
    /// is their bytes', or which have none, with no NaN to count and no box to grow from each value.
    /// </summary>
    internal bool BoundsByEntries => _box is null && _domain is StatisticsDomain.Binary or StatisticsDomain.Utf8 or StatisticsDomain.None;

    /// <summary>Adds a closed page: <paramref name="values"/> PLAIN values in <paramref name="plain"/>, and its entries without one.</summary>
    internal void AddPage(ReadOnlySpan<byte> plain, int values, int nulls)
    {
        _nulls += nulls;
        _box?.AddPlain(plain, values);
        if (_domain == StatisticsDomain.None)
        {
            return;
        }

        if (values == 0)
        {
            _pages.Add((true, nulls, 0, 0, 0));
            return;
        }

        Span<byte> lowScratch = stackalloc byte[8];
        Span<byte> highScratch = stackalloc byte[8];
        Extremes(plain, values, lowScratch, highScratch, out ReadOnlySpan<byte> low, out ReadOnlySpan<byte> high, out long nans);
        _nans += nans;
        Bound(low, high, nulls);
    }

    /// <summary>
    /// Adds a closed page of byte arrays of <paramref name="lengths"/>, back to back in <paramref name="data"/>, and its entries
    /// without one: a column's that <see cref="BoundsByEntries"/> says has no box to grow.
    /// </summary>
    internal void AddPage(ReadOnlySpan<byte> data, ReadOnlySpan<int> lengths, int nulls)
    {
        _nulls += nulls;
        if (_domain == StatisticsDomain.None)
        {
            return;
        }

        if (lengths.IsEmpty)
        {
            _pages.Add((true, nulls, 0, 0, 0));
            return;
        }

        TextExtremes(data, lengths, out ReadOnlySpan<byte> low, out ReadOnlySpan<byte> high);
        Bound(low, high, nulls);
    }

    /// <summary>
    /// Adds a closed page of dictionary codes, bounded by the entries it takes: those <paramref name="seen"/> marks with a 1,
    /// one at least and whole words of marks, of the dictionary's PLAIN byte arrays <paramref name="entries"/>, entry i
    /// between <paramref name="starts"/> i and i + 1.
    /// </summary>
    internal void AddEntries(ReadOnlySpan<byte> entries, ReadOnlySpan<int> starts, ReadOnlySpan<byte> seen, int nulls)
    {
        _nulls += nulls;
        if (_domain == StatisticsDomain.None)
        {
            return;
        }

        EntryExtremes(entries, starts, seen, out ReadOnlySpan<byte> low, out ReadOnlySpan<byte> high);
        Bound(low, high, nulls);
    }

    /// <summary>Notes a page's bounds, from its least and its greatest value, and widens the chunk's to them.</summary>
    private void Bound(ReadOnlySpan<byte> low, ReadOnlySpan<byte> high, int nulls)
    {
        int at = _bounds.WrittenCount;
        int minLength = Lower(low, out bool minExact);
        int maxLength = Upper(high, out bool maxExact);
        _pages.Add((false, nulls, at, minLength, maxLength));
        ReadOnlySpan<byte> bounds = _bounds.WrittenSpan;
        ReadOnlySpan<byte> min = bounds.Slice(at, minLength);
        ReadOnlySpan<byte> max = bounds.Slice(at + minLength, maxLength);

        // Ties go to the exact bound: an inexact one equal to it bounds no value past it.
        ReadOnlySpan<byte> least = bounds.Slice(_minAt, _minLength);
        if (!_bounded || Compare(min, least) < 0 || (Compare(min, least) == 0 && minExact))
        {
            (_minAt, _minLength) = (at, minLength);
            _minExact = minExact;
        }

        ReadOnlySpan<byte> most = bounds.Slice(_maxAt, _maxLength);
        if (!_bounded || Compare(max, most) > 0 || (Compare(max, most) == 0 && maxExact))
        {
            (_maxAt, _maxLength) = (at + minLength, maxLength);
            _maxExact = maxExact;
        }

        _bounded = true;
    }

    /// <summary>The chunk's statistics, closed; the gathering starts over for the next chunk.</summary>
    internal WrittenStatistics Close()
    {
        byte[] bounds = _bounds.WrittenCount == 0 ? [] : _bounds.WrittenSpan.ToArray();
        PageStatistics[] pages = new PageStatistics[_pages.Count];
        for (int i = 0; i < pages.Length; i++)
        {
            (bool nullPage, long nulls, int at, int minLength, int maxLength) = _pages[i];
            pages[i] = new PageStatistics(nullPage, nulls, bounds, at, minLength, maxLength);
        }

        byte[] min = _bounded ? bounds.AsSpan(_minAt, _minLength).ToArray() : [];
        byte[] max = _bounded ? bounds.AsSpan(_maxAt, _maxLength).ToArray() : [];
        WrittenStatistics written = new(
            _bounded, min, max, _minExact, _maxExact, _nulls, CountsNans, _nans, pages, OrderOf(pages),
            _box?.Close(_geospatial == LogicalTypeKind.Geography));
        _pages.Clear();
        _bounds.ResetWrittenCount();
        (_minAt, _minLength, _maxAt, _maxLength) = (0, 0, 0, 0);
        _bounded = false;
        _minExact = false;
        _maxExact = false;
        _nulls = 0;
        _nans = 0;
        return written;
    }

    /// <summary>Whether the pages' bounds climb, fall, or neither, the pages without a value left out.</summary>
    private BoundaryOrder OrderOf(PageStatistics[] pages)
    {
        bool ascending = true;
        bool descending = true;
        PageStatistics? previous = null;
        foreach (PageStatistics page in pages)
        {
            if (page.NullPage)
            {
                continue;
            }

            if (previous is { } before)
            {
                int min = Compare(before.Min, page.Min);
                int max = Compare(before.Max, page.Max);
                ascending &= min <= 0 && max <= 0;
                descending &= min >= 0 && max >= 0;
            }

            previous = page;
        }

        return ascending ? BoundaryOrder.Ascending : descending ? BoundaryOrder.Descending : BoundaryOrder.Unordered;
    }

    /// <summary>The page's least and greatest values, PLAIN, and its NaNs.</summary>
    private void Extremes(ReadOnlySpan<byte> plain, int count, Span<byte> lowScratch, Span<byte> highScratch, out ReadOnlySpan<byte> low, out ReadOnlySpan<byte> high, out long nans)
    {
        nans = 0;
        switch (_domain)
        {
            case StatisticsDomain.Signed32:
                BlockStatsPass.Bounds(MemoryMarshal.Cast<byte, int>(plain[..(count * 4)]), out int min32, out int max32);
                BinaryPrimitives.WriteInt32LittleEndian(lowScratch, min32);
                BinaryPrimitives.WriteInt32LittleEndian(highScratch, max32);
                low = lowScratch[..4];
                high = highScratch[..4];
                return;
            case StatisticsDomain.Unsigned32:
                BlockStatsPass.Bounds(MemoryMarshal.Cast<byte, uint>(plain[..(count * 4)]), out uint minU32, out uint maxU32);
                BinaryPrimitives.WriteUInt32LittleEndian(lowScratch, minU32);
                BinaryPrimitives.WriteUInt32LittleEndian(highScratch, maxU32);
                low = lowScratch[..4];
                high = highScratch[..4];
                return;
            case StatisticsDomain.Signed64:
                BlockStatsPass.Bounds(MemoryMarshal.Cast<byte, long>(plain[..(count * 8)]), out long min64, out long max64);
                BinaryPrimitives.WriteInt64LittleEndian(lowScratch, min64);
                BinaryPrimitives.WriteInt64LittleEndian(highScratch, max64);
                low = lowScratch[..8];
                high = highScratch[..8];
                return;
            case StatisticsDomain.Unsigned64:
                BlockStatsPass.Bounds(MemoryMarshal.Cast<byte, ulong>(plain[..(count * 8)]), out ulong minU64, out ulong maxU64);
                BinaryPrimitives.WriteUInt64LittleEndian(lowScratch, minU64);
                BinaryPrimitives.WriteUInt64LittleEndian(highScratch, maxU64);
                low = lowScratch[..8];
                high = highScratch[..8];
                return;
            case StatisticsDomain.Float32:
                nans = FloatExtremes(MemoryMarshal.Cast<byte, int>(plain[..(count * 4)]), out int lowBits32, out int highBits32);
                BinaryPrimitives.WriteInt32LittleEndian(lowScratch, lowBits32);
                BinaryPrimitives.WriteInt32LittleEndian(highScratch, highBits32);
                low = lowScratch[..4];
                high = highScratch[..4];
                return;
            case StatisticsDomain.Float64:
                nans = DoubleExtremes(MemoryMarshal.Cast<byte, long>(plain[..(count * 8)]), out long lowBits64, out long highBits64);
                BinaryPrimitives.WriteInt64LittleEndian(lowScratch, lowBits64);
                BinaryPrimitives.WriteInt64LittleEndian(highScratch, highBits64);
                low = lowScratch[..8];
                high = highScratch[..8];
                return;
            case StatisticsDomain.Float16:
                nans = HalfExtremes(MemoryMarshal.Cast<byte, short>(plain[..(count * 2)]), out short lowBits16, out short highBits16);
                BinaryPrimitives.WriteInt16LittleEndian(lowScratch, lowBits16);
                BinaryPrimitives.WriteInt16LittleEndian(highScratch, highBits16);
                low = lowScratch[..2];
                high = highScratch[..2];
                return;
            case StatisticsDomain.Boolean:
                int ones = BitmapKernels.CountSet(plain, 0, count);
                lowScratch[0] = (byte)(ones == count ? 1 : 0);
                highScratch[0] = (byte)(ones > 0 ? 1 : 0);
                low = lowScratch[..1];
                high = highScratch[..1];
                return;
            case StatisticsDomain.Binary:
            case StatisticsDomain.Utf8:
                PrefixedExtremes(plain, count, out low, out high);
                return;
            default:
                FixedExtremes(plain, count, out low, out high);
                return;
        }
    }

    /// <summary>The least and greatest of length-prefixed byte arrays.</summary>
    private static void PrefixedExtremes(ReadOnlySpan<byte> plain, int count, out ReadOnlySpan<byte> low, out ReadOnlySpan<byte> high)
    {
        TextBounds bounds = default;
        int at = 0;
        for (int i = 0; i < count; i++)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(plain[at..]);
            at += sizeof(int);
            bounds.Add(plain, at, length);
            at += length;
        }

        low = bounds.Low;
        high = bounds.High;
    }

    /// <summary>The least and greatest of the byte arrays of <paramref name="lengths"/>, back to back in <paramref name="data"/>.</summary>
    private static void TextExtremes(ReadOnlySpan<byte> data, ReadOnlySpan<int> lengths, out ReadOnlySpan<byte> low, out ReadOnlySpan<byte> high)
    {
        TextBounds bounds = default;
        int at = 0;
        foreach (int length in lengths)
        {
            bounds.Add(data, at, length);
            at += length;
        }

        low = bounds.Low;
        high = bounds.High;
    }

    /// <summary>
    /// The least and greatest of the PLAIN byte arrays <paramref name="entries"/> that <paramref name="seen"/> marks, eight of its
    /// bytes looked at together.
    /// </summary>
    private static void EntryExtremes(ReadOnlySpan<byte> entries, ReadOnlySpan<int> starts, ReadOnlySpan<byte> seen, out ReadOnlySpan<byte> low, out ReadOnlySpan<byte> high)
    {
        TextBounds bounds = default;
        for (int at = 0; at < seen.Length; at += sizeof(ulong))
        {
            for (ulong marks = BinaryPrimitives.ReadUInt64LittleEndian(seen[at..]); marks != 0; marks &= marks - 1)
            {
                int entry = at + (BitOperations.TrailingZeroCount(marks) >> 3);
                int start = starts[entry] + sizeof(int);
                bounds.Add(entries, start, starts[entry + 1] - start);
            }
        }

        low = bounds.Low;
        high = bounds.High;
    }

    /// <summary>
    /// The least and greatest of byte arrays, as unsigned bytes: each value's first eight bytes, big-endian, an integer whose
    /// order is theirs, so that a value is compared whole only where its prefix ties a bound's and one of the two runs past it.
    /// </summary>
    /// <remarks>
    /// A prefix is one read of a word wherever eight bytes follow the value's start in the page, its
    /// bytes past the value masked off. Two values of eight bytes or fewer whose prefixes tie hold the
    /// same bytes up to the shorter's end, past which the longer holds zeros: the shorter is the
    /// lesser, and two of one length are equal.
    /// </remarks>
    private ref struct TextBounds
    {
        internal ReadOnlySpan<byte> Low;
        internal ReadOnlySpan<byte> High;
        private ulong _lowKey;
        private ulong _highKey;
        private bool _any;

        /// <summary>Adds the <paramref name="length"/> bytes at <paramref name="start"/> of <paramref name="page"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Add(ReadOnlySpan<byte> page, int start, int length)
        {
            ReadOnlySpan<byte> value = page.Slice(start, length);
            ulong key = start <= page.Length - sizeof(ulong) ? WordPrefix(page[start..], length) : Prefix(value);
            if (!_any)
            {
                Low = value;
                High = value;
                _lowKey = key;
                _highKey = key;
                _any = true;
                return;
            }

            if (key < _lowKey || (key == _lowKey && Below(value, Low)))
            {
                Low = value;
                _lowKey = key;
            }

            if (key > _highKey || (key == _highKey && Below(High, value)))
            {
                High = value;
                _highKey = key;
            }
        }
    }

    /// <summary>The first <paramref name="length"/> bytes, eight at most, of the eight <paramref name="bytes"/> starts with, as <see cref="Prefix"/> reads them.</summary>
    private static ulong WordPrefix(ReadOnlySpan<byte> bytes, int length)
    {
        ulong word = BinaryPrimitives.ReadUInt64BigEndian(bytes);
        return length >= sizeof(ulong) ? word : word & ~(ulong.MaxValue >> (length * 8));
    }

    /// <summary>Whether <paramref name="value"/> orders before <paramref name="bound"/>, whose prefix ties its.</summary>
    private static bool Below(ReadOnlySpan<byte> value, ReadOnlySpan<byte> bound)
    {
        int shorter = Math.Min(value.Length, bound.Length);
        if (shorter <= sizeof(ulong))
        {
            // The two hold the same bytes up to the shorter's end, which makes it the lesser.
            return value.Length < bound.Length;
        }

        // Sixteen bytes a step past the prefix, as the values of a column of paths or addresses tie for long.
        int at = sizeof(ulong);
        for (; at <= shorter - Vector128<byte>.Count; at += Vector128<byte>.Count)
        {
            uint differ = ~Vector128.Equals(Vector128.Create(value[at..]), Vector128.Create(bound[at..])).ExtractMostSignificantBits() & 0xFFFF;
            if (differ != 0)
            {
                at += BitOperations.TrailingZeroCount(differ);
                return value[at] < bound[at];
            }
        }

        return value[at..].SequenceCompareTo(bound[at..]) < 0;
    }

    /// <summary>A byte array's first eight bytes as a big-endian integer, zeros past its end.</summary>
    private static ulong Prefix(ReadOnlySpan<byte> value)
    {
        if (value.Length >= sizeof(ulong))
        {
            return BinaryPrimitives.ReadUInt64BigEndian(value);
        }

        ulong key = 0;
        for (int b = 0; b < value.Length; b++)
        {
            key |= (ulong)value[b] << (56 - (8 * b));
        }

        return key;
    }

    /// <summary>
    /// The least and greatest of values of the column's fixed width, in the domain's order: from eight bytes on, each
    /// value's first eight as a big-endian key, a decimal's sign bit flipped so that its two's complement orders as the
    /// key does unsigned, its bytes past them compared, unsigned in either domain, only where its key ties a bound's.
    /// </summary>
    private void FixedExtremes(ReadOnlySpan<byte> plain, int count, out ReadOnlySpan<byte> low, out ReadOnlySpan<byte> high)
    {
        low = plain[.._width];
        high = low;
        if (_width >= sizeof(ulong) && _domain is StatisticsDomain.Decimal or StatisticsDomain.Fixed)
        {
            ulong flip = _domain == StatisticsDomain.Decimal ? 1UL << 63 : 0;
            ulong lowKey = BinaryPrimitives.ReadUInt64BigEndian(low) ^ flip;
            ulong highKey = lowKey;
            for (int i = 1; i < count; i++)
            {
                ReadOnlySpan<byte> value = plain.Slice(i * _width, _width);
                ulong key = BinaryPrimitives.ReadUInt64BigEndian(value) ^ flip;
                if (key < lowKey || (key == lowKey && value[sizeof(ulong)..].SequenceCompareTo(low[sizeof(ulong)..]) < 0))
                {
                    low = value;
                    lowKey = key;
                }

                if (key > highKey || (key == highKey && value[sizeof(ulong)..].SequenceCompareTo(high[sizeof(ulong)..]) > 0))
                {
                    high = value;
                    highKey = key;
                }
            }

            return;
        }

        for (int i = 1; i < count; i++)
        {
            ReadOnlySpan<byte> value = plain.Slice(i * _width, _width);
            if (Compare(value, low) < 0)
            {
                low = value;
            }

            if (Compare(value, high) > 0)
            {
                high = value;
            }
        }
    }

    /// <summary>
    /// The least and greatest non-NaN floats in IEEE 754's total order, by their bits; the NaNs.
    /// When every value is NaN, the least and greatest NaN, as the standard asks.
    /// </summary>
    internal static long FloatExtremes(ReadOnlySpan<int> bits, out int low, out int high)
    {
        long nans = 0;
        int lowKey = int.MaxValue;
        int highKey = int.MinValue;
        int i = VectorExtremes(bits, 0x7FFF_FFFF, 0x7F80_0000, ref nans, ref lowKey, ref highKey);
        foreach (int value in bits[i..])
        {
            if ((value & 0x7FFF_FFFF) > 0x7F80_0000)
            {
                nans++;
                continue;
            }

            int key = Key(value);
            lowKey = Math.Min(lowKey, key);
            highKey = Math.Max(highKey, key);
        }

        if (nans == bits.Length)
        {
            foreach (int value in bits)
            {
                lowKey = Math.Min(lowKey, Key(value));
                highKey = Math.Max(highKey, Key(value));
            }
        }

        low = Key(lowKey);
        high = Key(highKey);
        return nans;
    }

    /// <summary><see cref="FloatExtremes"/> of doubles.</summary>
    internal static long DoubleExtremes(ReadOnlySpan<long> bits, out long low, out long high)
    {
        long nans = 0;
        long lowKey = long.MaxValue;
        long highKey = long.MinValue;
        int i = VectorExtremes(bits, 0x7FFF_FFFF_FFFF_FFFFL, 0x7FF0_0000_0000_0000L, ref nans, ref lowKey, ref highKey);
        foreach (long value in bits[i..])
        {
            if ((value & 0x7FFF_FFFF_FFFF_FFFF) > 0x7FF0_0000_0000_0000)
            {
                nans++;
                continue;
            }

            long key = Key(value);
            lowKey = Math.Min(lowKey, key);
            highKey = Math.Max(highKey, key);
        }

        if (nans == bits.Length)
        {
            foreach (long value in bits)
            {
                lowKey = Math.Min(lowKey, Key(value));
                highKey = Math.Max(highKey, Key(value));
            }
        }

        low = Key(lowKey);
        high = Key(highKey);
        return nans;
    }

    /// <summary>
    /// The vectors' share of <see cref="FloatExtremes"/>, of floats' or doubles' bits: the keys of the total order without
    /// a branch, a negative value's magnitude flipped, a NaN's replaced by the bound neither end keeps, and counted, in
    /// 256-bit vectors, or 128-bit ones where those are the machine's widest, as on ARM64; the values done, which the
    /// caller's scalar loop goes on from. A 512-bit tier measured slower on Zen 4 (0.140 -> 0.160 ns a double).
    /// </summary>
    private static int VectorExtremes<T>(ReadOnlySpan<T> bits, T magnitudeMask, T infinityBits, ref long nans, ref T lowKey, ref T highKey)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        ref T input = ref MemoryMarshal.GetReference(bits);
        int i = 0;
        if (Vector256.IsHardwareAccelerated && bits.Length >= Vector256<T>.Count)
        {
            Vector256<T> magnitude = Vector256.Create(magnitudeMask);
            Vector256<T> infinity = Vector256.Create(infinityBits);
            Vector256<T> top = Vector256.Create(T.MaxValue);
            Vector256<T> bottom = Vector256.Create(T.MinValue);
            Vector256<T> lows = top;
            Vector256<T> highs = bottom;
            for (; i <= bits.Length - Vector256<T>.Count; i += Vector256<T>.Count)
            {
                Vector256<T> value = Vector256.LoadUnsafe(ref input, (nuint)i);
                Vector256<T> nan = Vector256.GreaterThan(value & magnitude, infinity);
                Vector256<T> key = value ^ (Vector256.LessThan(value, Vector256<T>.Zero) & magnitude);
                nans += BitOperations.PopCount(nan.ExtractMostSignificantBits());
                lows = Vector256.Min(lows, Vector256.ConditionalSelect(nan, top, key));
                highs = Vector256.Max(highs, Vector256.ConditionalSelect(nan, bottom, key));
            }

            for (int lane = 0; lane < Vector256<T>.Count; lane++)
            {
                lowKey = T.Min(lowKey, lows[lane]);
                highKey = T.Max(highKey, highs[lane]);
            }

            return i;
        }

        if (Vector128.IsHardwareAccelerated && bits.Length >= Vector128<T>.Count)
        {
            Vector128<T> magnitude = Vector128.Create(magnitudeMask);
            Vector128<T> infinity = Vector128.Create(infinityBits);
            Vector128<T> top = Vector128.Create(T.MaxValue);
            Vector128<T> bottom = Vector128.Create(T.MinValue);
            Vector128<T> lows = top;
            Vector128<T> highs = bottom;
            for (; i <= bits.Length - Vector128<T>.Count; i += Vector128<T>.Count)
            {
                Vector128<T> value = Vector128.LoadUnsafe(ref input, (nuint)i);
                Vector128<T> nan = Vector128.GreaterThan(value & magnitude, infinity);
                Vector128<T> key = value ^ (Vector128.LessThan(value, Vector128<T>.Zero) & magnitude);
                nans += BitOperations.PopCount(nan.ExtractMostSignificantBits());
                lows = Vector128.Min(lows, Vector128.ConditionalSelect(nan, top, key));
                highs = Vector128.Max(highs, Vector128.ConditionalSelect(nan, bottom, key));
            }

            for (int lane = 0; lane < Vector128<T>.Count; lane++)
            {
                lowKey = T.Min(lowKey, lows[lane]);
                highKey = T.Max(highKey, highs[lane]);
            }
        }

        return i;
    }

    /// <summary><see cref="FloatExtremes"/> of half floats.</summary>
    private static long HalfExtremes(ReadOnlySpan<short> bits, out short low, out short high)
    {
        long nans = 0;
        short lowKey = short.MaxValue;
        short highKey = short.MinValue;
        foreach (short value in bits)
        {
            if ((value & 0x7FFF) > 0x7C00)
            {
                nans++;
                continue;
            }

            short key = Key(value);
            lowKey = Math.Min(lowKey, key);
            highKey = Math.Max(highKey, key);
        }

        if (nans == bits.Length)
        {
            foreach (short value in bits)
            {
                lowKey = Math.Min(lowKey, Key(value));
                highKey = Math.Max(highKey, Key(value));
            }
        }

        low = Key(lowKey);
        high = Key(highKey);
        return nans;
    }

    // A float's bits as an integer whose signed order is IEEE 754's total order: a negative one's
    // magnitude bits flipped. The map is its own inverse.
    private static int Key(int bits) => bits < 0 ? bits ^ 0x7FFF_FFFF : bits;

    private static long Key(long bits) => bits < 0 ? bits ^ 0x7FFF_FFFF_FFFF_FFFF : bits;

    private static short Key(short bits) => bits < 0 ? (short)(bits ^ 0x7FFF) : bits;

    /// <summary>Two PLAIN bounds compared in the domain's order.</summary>
    private int Compare(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => _domain switch
    {
        StatisticsDomain.Signed32 => BinaryPrimitives.ReadInt32LittleEndian(a).CompareTo(BinaryPrimitives.ReadInt32LittleEndian(b)),
        StatisticsDomain.Unsigned32 => BinaryPrimitives.ReadUInt32LittleEndian(a).CompareTo(BinaryPrimitives.ReadUInt32LittleEndian(b)),
        StatisticsDomain.Signed64 => BinaryPrimitives.ReadInt64LittleEndian(a).CompareTo(BinaryPrimitives.ReadInt64LittleEndian(b)),
        StatisticsDomain.Unsigned64 => BinaryPrimitives.ReadUInt64LittleEndian(a).CompareTo(BinaryPrimitives.ReadUInt64LittleEndian(b)),
        StatisticsDomain.Float32 => Key(BinaryPrimitives.ReadInt32LittleEndian(a)).CompareTo(Key(BinaryPrimitives.ReadInt32LittleEndian(b))),
        StatisticsDomain.Float64 => Key(BinaryPrimitives.ReadInt64LittleEndian(a)).CompareTo(Key(BinaryPrimitives.ReadInt64LittleEndian(b))),
        StatisticsDomain.Float16 => Key(BinaryPrimitives.ReadInt16LittleEndian(a)).CompareTo(Key(BinaryPrimitives.ReadInt16LittleEndian(b))),
        StatisticsDomain.Decimal => SignedCompare(a, b),
        _ => a.SequenceCompareTo(b),
    };

    /// <summary>Big-endian two's complement of one length compared: the sign byte signed, the rest unsigned.</summary>
    private static int SignedCompare(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int sign = ((sbyte)a[0]).CompareTo((sbyte)b[0]);
        return sign != 0 ? sign : a[1..].SequenceCompareTo(b[1..]);
    }

    /// <summary>A lower bound of at most <see cref="BoundBytes"/>, cut for a byte array, appended to the chunk's bounds, and whether it is the value itself; its length.</summary>
    private int Lower(ReadOnlySpan<byte> value, out bool exact)
    {
        exact = true;
        if (_domain is not (StatisticsDomain.Binary or StatisticsDomain.Utf8) || value.Length <= BoundBytes)
        {
            _bounds.Write(value);
            return value.Length;
        }

        exact = false;
        int cut = _domain == StatisticsDomain.Utf8 ? CodePointBoundary(value, BoundBytes) : BoundBytes;
        _bounds.Write(value[..cut]);
        return cut;
    }

    /// <summary>
    /// An upper bound of about <see cref="BoundBytes"/>, raised for a byte array, appended to the chunk's bounds, and
    /// whether it is the value itself; its length.
    /// </summary>
    private int Upper(ReadOnlySpan<byte> value, out bool exact)
    {
        exact = true;
        if (_domain is not (StatisticsDomain.Binary or StatisticsDomain.Utf8) || value.Length <= BoundBytes)
        {
            _bounds.Write(value);
            return value.Length;
        }

        byte[]? raised = _domain == StatisticsDomain.Utf8 ? RaiseText(value) : RaiseBytes(value);
        if (raised is null)
        {
            // Nothing in the prefix can be raised: the value itself is the bound.
            _bounds.Write(value);
            return value.Length;
        }

        exact = false;
        _bounds.Write(raised);
        return raised.Length;
    }

    /// <summary>The prefix of <see cref="BoundBytes"/> bytes with its last byte that is not 0xFF raised, those after it dropped; null when all are 0xFF.</summary>
    private static byte[]? RaiseBytes(ReadOnlySpan<byte> value)
    {
        for (int last = BoundBytes - 1; last >= 0; last--)
        {
            if (value[last] != 0xFF)
            {
                byte[] raised = value[..(last + 1)].ToArray();
                raised[last]++;
                return raised;
            }
        }

        return null;
    }

    /// <summary>The prefix cut at a code point, its last code point that can be raised raised past the surrogates; null when none can.</summary>
    private static byte[]? RaiseText(ReadOnlySpan<byte> value)
    {
        ReadOnlySpan<byte> prefix = value[..CodePointBoundary(value, BoundBytes)];
        List<int> starts = [];
        for (int at = 0; at < prefix.Length;)
        {
            if (System.Text.Rune.DecodeFromUtf8(prefix[at..], out _, out int consumed) != System.Buffers.OperationStatus.Done)
            {
                return null;
            }

            starts.Add(at);
            at += consumed;
        }

        for (int k = starts.Count - 1; k >= 0; k--)
        {
            System.Text.Rune.DecodeFromUtf8(prefix[starts[k]..], out System.Text.Rune rune, out _);
            if (rune.Value >= 0x10FFFF)
            {
                continue;
            }

            int next = rune.Value + 1;
            if (next is >= 0xD800 and <= 0xDFFF)
            {
                next = 0xE000;
            }

            Span<byte> encoded = stackalloc byte[4];
            int length = new System.Text.Rune(next).EncodeToUtf8(encoded);
            byte[] raised = new byte[starts[k] + length];
            prefix[..starts[k]].CopyTo(raised);
            encoded[..length].CopyTo(raised.AsSpan(starts[k]));
            return raised;
        }

        return null;
    }

    /// <summary>The longest prefix of at most <paramref name="limit"/> bytes that ends between code points.</summary>
    private static int CodePointBoundary(ReadOnlySpan<byte> value, int limit)
    {
        int cut = Math.Min(limit, value.Length);
        while (cut > 0 && cut < value.Length && (value[cut] & 0xC0) == 0x80)
        {
            cut--;
        }

        return cut;
    }
}
