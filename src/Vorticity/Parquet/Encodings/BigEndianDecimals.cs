using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Vorticity.Parquet.Encodings;

/// <summary>
/// DECIMAL values stored as big-endian two's complement, in fixed-length or length-prefixed byte
/// arrays, sign-extended into the little-endian storage of their precision: 4, 8, 16 or 32 bytes.
/// </summary>
/// <remarks>
/// A value is read where its bytes start, as many bytes as its storage holds, big-endian, then
/// shifted right arithmetically by the bytes past its own: the load reverses the bytes and the shift
/// extends the sign, in a few instructions for a storage of 4 or 8 bytes, and for 16 in two loads and
/// a 128-bit shift. A fixed-length column stored in 16 bytes or fewer is widened a register of values at
/// a time: a byte shuffle reverses each value's bytes and repeats its first, whose sign a comparison
/// spreads over the bytes past it. A value whose storage's worth of bytes runs past the source, the last
/// few, is widened a byte at a time, and so is a storage of 32 bytes.
/// </remarks>
[SkipLocalsInit]
internal static class BigEndianDecimals
{
    /// <summary>
    /// Widens <paramref name="count"/> values of <paramref name="width"/> bytes each, back to back in
    /// <paramref name="source"/>, into <paramref name="slot"/> bytes each of <paramref name="into"/>.
    /// The caller has checked that <paramref name="width"/> is at most <paramref name="slot"/> and that
    /// <paramref name="source"/> holds the values.
    /// </summary>
    internal static void WidenFixed(ReadOnlySpan<byte> source, int width, Span<byte> into, int slot, int count)
    {
        // Held to their lengths here, the source and the storage hold the registers' loads and stores.
        source = source[..checked(count * width)];
        into = into[..checked(count * slot)];
        int i = slot is 4 or 8 or 16 && width > 0 && width <= slot && Vector128.IsHardwareAccelerated ? Registers(source, width, into, slot, count) : 0;
        for (; i < count; i++)
        {
            Widen(source, i * width, width, into.Slice(i * slot, slot));
        }
    }

    /// <summary>
    /// Widens the value of <paramref name="width"/> bytes at <paramref name="position"/> of
    /// <paramref name="source"/> into <paramref name="into"/>, its storage: by a big-endian load and an
    /// arithmetic shift where the storage's worth of bytes lies in the source, a byte at a time otherwise.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Widen(ReadOnlySpan<byte> source, int position, int width, Span<byte> into)
    {
        int slot = into.Length;
        if (width == 0)
        {
            into.Clear();
            return;
        }

        if (width > slot)
        {
            Narrow(source.Slice(position, width), into);
            return;
        }

        if (source.Length - position >= slot)
        {
            ReadOnlySpan<byte> at = source[position..];
            int shift = (slot - width) * 8;
            switch (slot)
            {
                case 4:
                    BinaryPrimitives.WriteInt32LittleEndian(into, BinaryPrimitives.ReadInt32BigEndian(at) >> shift);
                    return;
                case 8:
                    BinaryPrimitives.WriteInt64LittleEndian(into, BinaryPrimitives.ReadInt64BigEndian(at) >> shift);
                    return;
                case 16:
                    BinaryPrimitives.WriteInt128LittleEndian(into, BinaryPrimitives.ReadInt128BigEndian(at) >> shift);
                    return;
            }
        }

        Bytes(source.Slice(position, width), into);
    }

    /// <summary>
    /// A value stored in more bytes than its storage: other writers lay a decimal out in a fixed length
    /// wider than its precision needs, its leading bytes the sign's extension, which are dropped. A
    /// leading byte that is not is a value past the precision.
    /// </summary>
    /// <exception cref="ParquetFormatException">The value does not fit its storage.</exception>
    private static void Narrow(ReadOnlySpan<byte> bigEndian, Span<byte> into)
    {
        int extra = bigEndian.Length - into.Length;
        byte sign = (bigEndian[extra] & 0x80) != 0 ? (byte)0xFF : (byte)0;
        if (bigEndian[..extra].ContainsAnyExcept(sign))
        {
            ParquetThrow.Format($"A decimal of {bigEndian.Length} bytes holds a value wider than the {into.Length} its precision allows.");
        }

        Bytes(bigEndian[extra..], into);
    }

    /// <summary>A value a byte at a time: its bytes reversed, and its sign repeated over the storage's bytes past them.</summary>
    private static void Bytes(ReadOnlySpan<byte> bigEndian, Span<byte> into)
    {
        byte sign = (bigEndian[0] & 0x80) != 0 ? (byte)0xFF : (byte)0;
        into.Fill(sign);
        for (int b = 0; b < bigEndian.Length; b++)
        {
            into[b] = bigEndian[bigEndian.Length - 1 - b];
        }
    }

    /// <summary>
    /// The values registers widen, as many a step as their storage fits in one, from the widest the machine has to 128 bits:
    /// every value but those whose step would load past the source; how many.
    /// </summary>
    private static int Registers(ReadOnlySpan<byte> source, int width, Span<byte> into, int slot, int count)
    {
        // Each value's bytes last first, then its first byte again in every place past them, which the sign comparison turns
        // into its sign. A register's values are counted from its load's first byte, a lane's from its own.
        Span<byte> order = stackalloc byte[64];
        Span<byte> past = stackalloc byte[64];
        for (int k = 0; k < 64; k++)
        {
            int at = k % slot;
            order[k] = (byte)((k / slot * width) + (at < width ? width - 1 - at : 0));
            past[k] = (byte)(at < width ? 0 : 0xFF);
        }

        ref byte from = ref MemoryMarshal.GetReference(source);
        ref byte to = ref MemoryMarshal.GetReference(into);
        int i = 0;
        if (Avx512Vbmi.IsSupported)
        {
            // A byte permute reaches all 64 bytes of a load, the whole step's values.
            Vector512<byte> permute = Vector512.Create<byte>(order);
            Vector512<byte> upper = Vector512.Create<byte>(past);
            int step = 64 / slot;
            for (; i + step <= count && ((long)i * width) + 64 <= source.Length; i += step)
            {
                Vector512<byte> reversed = Avx512Vbmi.PermuteVar64x8(Vector512.LoadUnsafe(ref from, (nuint)i * (nuint)width), permute);
                Vector512<byte> sign = Vector512.LessThan(reversed.AsSByte(), Vector512<sbyte>.Zero).AsByte();
                Vector512.ConditionalSelect(upper, sign, reversed).StoreUnsafe(ref to, (nuint)i * (nuint)slot);
            }
        }

        int lane = 16 / slot;
        Vector128<byte> shuffle = Vector128.Create<byte>(order[..16]);
        if (Avx2.IsSupported)
        {
            // Two loads of 16 bytes, each lane's at its first value.
            Vector256<byte> both = Vector256.Create(shuffle, shuffle);
            Vector256<byte> upper = Vector256.Create<byte>(past[..32]);
            for (; i + (2 * lane) <= count && ((long)(i + lane) * width) + 16 <= source.Length; i += 2 * lane)
            {
                Vector256<byte> loaded = Vector256.Create(
                    Vector128.LoadUnsafe(ref from, (nuint)i * (nuint)width),
                    Vector128.LoadUnsafe(ref from, (nuint)(i + lane) * (nuint)width));
                Vector256<byte> reversed = Avx2.Shuffle(loaded, both);
                Vector256<byte> sign = Vector256.LessThan(reversed.AsSByte(), Vector256<sbyte>.Zero).AsByte();
                Vector256.ConditionalSelect(upper, sign, reversed).StoreUnsafe(ref to, (nuint)i * (nuint)slot);
            }
        }

        Vector128<byte> places = Vector128.Create<byte>(past[..16]);
        for (; i + lane <= count && ((long)i * width) + 16 <= source.Length; i += lane)
        {
            Vector128<byte> reversed = Vector128.ShuffleNative(Vector128.LoadUnsafe(ref from, (nuint)i * (nuint)width), shuffle);
            Vector128<byte> sign = Vector128.LessThan(reversed.AsSByte(), Vector128<sbyte>.Zero).AsByte();
            Vector128.ConditionalSelect(places, sign, reversed).StoreUnsafe(ref to, (nuint)i * (nuint)slot);
        }

        return i;
    }
}
