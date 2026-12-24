using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Vorticity.Parquet.Encodings;

/// <summary>
/// Parquet's bit packing: values of a fixed width laid end to end from the least significant bit of
/// each byte, as the RLE/bit-packing hybrid, the delta encodings' miniblocks and ALP store them.
/// </summary>
/// <remarks>
/// <para>
/// Eight values of width <c>w</c> take exactly <c>w</c> bytes, a group, which is the unit every
/// path walks. The scalar path reads a 64-bit word per value; for widths up to 8 a group is one
/// word, which <c>PDEP</c> spreads into eight bytes and <c>PEXT</c> gathers back, but for the long
/// runs, which vectors unpack, and every run where <c>PDEP</c> is missing or slow. The vector paths
/// gather the bytes each value spans into its lane with a byte shuffle and shift each lane by its
/// own amount, which depends on the width alone and is laid out once per width.
/// </para>
/// <para>
/// No path reads past its source: the wide loads stop where fewer bytes remain than
/// they span, and the tail is read through a zero-padded copy.
/// </para>
/// </remarks>
[SkipLocalsInit]
internal static class BitPacking
{
    /// <summary>The bytes <paramref name="count"/> values of <paramref name="bitWidth"/> bits take.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long PackedBytes(long count, int bitWidth) => (count * bitWidth + 7) >> 3;

    /// <summary>The values from which a run of 8 bits or less goes to the vectors: a step of the widest.</summary>
    internal const int LongRun = 64;

    /// <summary>The widest a value of the vector paths may be: its bits, shifted by at most 7, stay within its 32-bit lane.</summary>
    private const int VectorWidth32 = 25;

    /// <summary>
    /// Unpacks <c>destination.Length</c> values of <paramref name="bitWidth"/> bits, 0 to 32, from
    /// <paramref name="source"/>, which holds at least <see cref="PackedBytes"/> of them.
    /// </summary>
    internal static void Unpack32(ReadOnlySpan<byte> source, int bitWidth, Span<uint> destination)
    {
        int count = destination.Length;
        if ((uint)bitWidth > 32)
        {
            ThrowWidth(bitWidth, 32);
        }

        if (source.Length < PackedBytes(count, bitWidth))
        {
            ParquetThrow.Truncated("bit-packed run");
        }

        if (bitWidth == 0)
        {
            destination.Clear();
            return;
        }

        if (bitWidth == 32)
        {
            MemoryMarshal.Cast<byte, uint>(source[..(count * 4)]).CopyTo(destination);
            if (!BitConverter.IsLittleEndian)
            {
                BinaryPrimitives.ReverseEndianness(destination, destination);
            }

            return;
        }

        int done = 0;
        if (bitWidth <= VectorWidth32)
        {
            if (Avx512Vbmi.IsSupported && Avx512F.IsSupported)
            {
                done = Unpack32Avx512(source, bitWidth, destination);
            }
            else if (Avx2.IsSupported)
            {
                done = Unpack32Avx2(source, bitWidth, destination);
            }
            else if (AdvSimd.Arm64.IsSupported)
            {
                done = Unpack32Neon(source, bitWidth, destination);
            }
        }

        Unpack32Scalar(source, bitWidth, destination, done);
    }

    /// <summary>
    /// Unpacks <c>destination.Length</c> values of <paramref name="bitWidth"/> bits, 0 to 8, one byte
    /// each: levels, and a dictionary's codes when it has at most 256 entries.
    /// </summary>
    internal static void Unpack8(ReadOnlySpan<byte> source, int bitWidth, Span<byte> destination)
    {
        int count = destination.Length;
        if ((uint)bitWidth > 8)
        {
            ThrowWidth(bitWidth, 8);
        }

        if (source.Length < PackedBytes(count, bitWidth))
        {
            ParquetThrow.Truncated("bit-packed run");
        }

        if (bitWidth == 0)
        {
            destination.Clear();
            return;
        }

        if (bitWidth == 8)
        {
            source[..count].CopyTo(destination);
            return;
        }

        // A group of eight values is bitWidth bytes, at most seven: one word holds it, and PDEP lays
        // each value in a byte of its own, after the vectors, which take the most of a long run.
        int groups = count >> 3;
        int group = count < (Avx512Vbmi.IsSupported ? LongRun : Vector128<byte>.Count) ? 0 : Unpack8Vectors(source, bitWidth, destination) >> 3;
        ref byte input = ref MemoryMarshal.GetReference(source);
        ref byte output = ref MemoryMarshal.GetReference(destination);
        if (Vorticity.Arrays.Kernels.FastBitDeposits.IsSupported && BitConverter.IsLittleEndian)
        {
            ulong lanes = 0x0101010101010101UL * ((1UL << bitWidth) - 1);

            // Group g reads the 8 bytes from g × width, so it fits while g × width + 8 holds in the source.
            int safe = source.Length < 8 ? 0 : Math.Min(groups, (source.Length - 8) / bitWidth + 1);
            for (; group < safe; group++)
            {
                ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref input, group * bitWidth));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref output, group * 8), Bmi2.X64.ParallelBitDeposit(word, lanes));
            }
        }

        ulong mask = (1UL << bitWidth) - 1;
        Span<byte> padded = stackalloc byte[8];
        for (; group < groups; group++)
        {
            ulong word = Word(source, group * bitWidth, padded);
            for (int j = 0; j < 8; j++)
            {
                Unsafe.Add(ref output, group * 8 + j) = (byte)((word >> (j * bitWidth)) & mask);
            }
        }

        int rest = count - groups * 8;
        if (rest > 0)
        {
            ulong word = Word(source, groups * bitWidth, padded);
            for (int j = 0; j < rest; j++)
            {
                Unsafe.Add(ref output, groups * 8 + j) = (byte)((word >> (j * bitWidth)) & mask);
            }
        }
    }

    /// <summary>
    /// The values of <paramref name="bitWidth"/> bits, 1 to 7, that vectors unpack into a byte each: a multiple of eight.
    /// </summary>
    /// <remarks>
    /// AVX-512 VBMI unpacks eight groups at a time: a byte permute brings each group's bytes, eight from its first, into a
    /// 64-bit lane, and one multishift takes the eight bits from each value's first into its byte. Where no fast PDEP
    /// spreads a group's word, sixteen values at a time: a byte shuffle brings the two bytes that span each value into a
    /// 16-bit lane, a product moves the value to the lane's high byte, whatever bit it starts at, and the high bytes narrow
    /// into one vector. The steps stop where a load would pass the source.
    /// </remarks>
    private static int Unpack8Vectors(ReadOnlySpan<byte> source, int bitWidth, Span<byte> destination)
    {
        int count = destination.Length;
        int i = 0;
        if (!BitConverter.IsLittleEndian)
        {
            return 0;
        }

        ref byte from = ref MemoryMarshal.GetReference(source);
        ref byte to = ref MemoryMarshal.GetReference(destination);
        byte mask = (byte)((1 << bitWidth) - 1);
        if (Avx512Vbmi.IsSupported)
        {
            Vector512<byte> index = Bytes512.Index[bitWidth];
            Vector512<byte> shifts = Bytes512.Shifts[bitWidth];
            Vector512<byte> keep = Vector512.Create(mask);
            for (; i + 64 <= count && ((i >> 3) * (long)bitWidth) + 64 <= source.Length; i += 64)
            {
                Vector512<byte> groups = Avx512Vbmi.PermuteVar64x8(Vector512.LoadUnsafe(ref from, (nuint)((i >> 3) * bitWidth)), index);
                (Avx512Vbmi.MultiShift(shifts, groups.AsUInt64()) & keep).StoreUnsafe(ref to, (nuint)i);
            }

            return i;
        }

        if (!Vorticity.Arrays.Kernels.FastBitDeposits.IsSupported && (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported))
        {
            Vector128<byte> low = Bytes128.Index[bitWidth * 2];
            Vector128<byte> high = Bytes128.Index[(bitWidth * 2) + 1];
            Vector128<ushort> lowScale = Bytes128.Scale[bitWidth * 2];
            Vector128<ushort> highScale = Bytes128.Scale[(bitWidth * 2) + 1];
            Vector128<byte> keep = Vector128.Create(mask);
            for (; i + 16 <= count && ((i >> 3) * (long)bitWidth) + 16 <= source.Length; i += 16)
            {
                Vector128<byte> groups = Vector128.LoadUnsafe(ref from, (nuint)((i >> 3) * bitWidth));
                Vector128<ushort> first = (Vector128.ShuffleNative(groups, low).AsUInt16() * lowScale) >>> 8;
                Vector128<ushort> second = (Vector128.ShuffleNative(groups, high).AsUInt16() * highScale) >>> 8;
                (Vector128.Narrow(first, second) & keep).StoreUnsafe(ref to, (nuint)i);
            }
        }

        return i;
    }

    /// <summary>
    /// Unpacks <c>destination.Length</c> values of <paramref name="bitWidth"/> bits, 0 to 64: the
    /// delta encodings' 64-bit miniblocks and ALP's doubles.
    /// </summary>
    internal static void Unpack64(ReadOnlySpan<byte> source, int bitWidth, Span<ulong> destination)
    {
        int count = destination.Length;
        if ((uint)bitWidth > 64)
        {
            ThrowWidth(bitWidth, 64);
        }

        if (source.Length < PackedBytes(count, bitWidth))
        {
            ParquetThrow.Truncated("bit-packed run");
        }

        if (bitWidth == 0)
        {
            destination.Clear();
            return;
        }

        if (bitWidth == 64)
        {
            MemoryMarshal.Cast<byte, ulong>(source[..(count * 8)]).CopyTo(destination);
            if (!BitConverter.IsLittleEndian)
            {
                BinaryPrimitives.ReverseEndianness(destination, destination);
            }

            return;
        }

        ulong mask = (1UL << bitWidth) - 1;
        ref byte input = ref MemoryMarshal.GetReference(source);
        int i = Unpack64Vectors(source, bitWidth, destination);

        // A value starts at most 7 bits into its first byte, so a width up to 57 fits one 64-bit
        // load; a wider one takes a second.
        long lastSafeByte = source.Length - 9;
        if (bitWidth <= 57)
        {
            for (; i < count; i++)
            {
                long bit = (long)i * bitWidth;
                long at = bit >> 3;
                if (at > lastSafeByte + 1)
                {
                    break;
                }

                ulong word = BinaryPrimitives.ReadUInt64LittleEndian(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref input, (nint)at), 8));
                destination[i] = (word >> (int)(bit & 7)) & mask;
            }
        }

        Span<byte> padded = stackalloc byte[16];
        for (; i < count; i++)
        {
            long bit = (long)i * bitWidth;
            int at = (int)(bit >> 3);
            int shift = (int)(bit & 7);
            int available = Math.Min(16, source.Length - at);
            padded.Clear();
            source.Slice(at, available).CopyTo(padded);
            ulong low = BinaryPrimitives.ReadUInt64LittleEndian(padded);
            ulong high = BinaryPrimitives.ReadUInt64LittleEndian(padded[8..]);
            ulong value = shift == 0 ? low : (low >> shift) | (high << (64 - shift));
            destination[i] = value & mask;
        }
    }

    /// <summary>
    /// The values of <paramref name="bitWidth"/> bits, 1 to 57, that vectors unpack, eight at a time: eight values take
    /// exactly <paramref name="bitWidth"/> bytes, so a block of them starts on a byte, and each value's eight bytes, from
    /// the byte it starts in, hold it, shifted by the bits it starts into that byte. AVX-512 VBMI picks the eight values'
    /// bytes out of one 64-byte load by one byte permute and shifts each lane by its own count; AVX2 and AdvSimd take two
    /// values from each sixteen bytes loaded at the first one's byte, by a byte shuffle within the lane. The blocks stop
    /// where a load would pass the source; the values unpacked, a multiple of eight.
    /// </summary>
    private static int Unpack64Vectors(ReadOnlySpan<byte> source, int bitWidth, Span<ulong> destination)
    {
        int count = destination.Length;
        if ((uint)(bitWidth - 1) > 56 || !BitConverter.IsLittleEndian || count < 8)
        {
            return 0;
        }

        ref byte from = ref MemoryMarshal.GetReference(source);
        ref ulong to = ref MemoryMarshal.GetReference(destination);
        ulong mask = (1UL << bitWidth) - 1;
        int i = 0;
        if (Avx512Vbmi.IsSupported)
        {
            Vector512<byte> index = Blocks8.Index[bitWidth];
            Vector512<ulong> shifts = Blocks8.Shifts[bitWidth];
            Vector512<ulong> keep = Vector512.Create(mask);
            for (; i + 8 <= count && ((long)(i >> 3) * bitWidth) + 64 <= source.Length; i += 8)
            {
                Vector512<byte> block = Vector512.LoadUnsafe(ref from, (nuint)((i >> 3) * bitWidth));
                Vector512<ulong> lanes = Avx512Vbmi.PermuteVar64x8(block, index).AsUInt64();
                (Avx512F.ShiftRightLogicalVariable(lanes, shifts) & keep).StoreUnsafe(ref to, (nuint)i);
            }

            return i;
        }

        int pair = bitWidth * 4;
        ReadOnlySpan<int> offsets = Blocks8.Offsets.AsSpan(pair, 4);
        ReadOnlySpan<Vector128<byte>> pairs = Blocks8.Pairs.AsSpan(pair, 4);
        ReadOnlySpan<Vector128<long>> pairShifts = Blocks8.PairShifts.AsSpan(pair, 4);
        int reach = offsets[3] + 16;
        if (Avx2.IsSupported)
        {
            Vector256<byte> low = Vector256.Create(pairs[0], pairs[1]);
            Vector256<byte> high = Vector256.Create(pairs[2], pairs[3]);
            Vector256<ulong> lowShifts = Vector256.Create(pairShifts[0], pairShifts[1]).AsUInt64();
            Vector256<ulong> highShifts = Vector256.Create(pairShifts[2], pairShifts[3]).AsUInt64();
            Vector256<ulong> keep = Vector256.Create(mask);
            nuint o0 = (nuint)offsets[0], o1 = (nuint)offsets[1], o2 = (nuint)offsets[2], o3 = (nuint)offsets[3];
            for (; i + 8 <= count && ((long)(i >> 3) * bitWidth) + reach <= source.Length; i += 8)
            {
                nuint at = (nuint)((i >> 3) * bitWidth);
                Vector256<byte> first = Vector256.Create(Vector128.LoadUnsafe(ref from, at + o0), Vector128.LoadUnsafe(ref from, at + o1));
                Vector256<byte> second = Vector256.Create(Vector128.LoadUnsafe(ref from, at + o2), Vector128.LoadUnsafe(ref from, at + o3));
                (Avx2.ShiftRightLogicalVariable(Avx2.Shuffle(first, low).AsUInt64(), lowShifts) & keep).StoreUnsafe(ref to, (nuint)i);
                (Avx2.ShiftRightLogicalVariable(Avx2.Shuffle(second, high).AsUInt64(), highShifts) & keep).StoreUnsafe(ref to, (nuint)i + 4);
            }

            return i;
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            // USHL shifts right by a negative count.
            Vector128<byte> m0 = pairs[0], m1 = pairs[1], m2 = pairs[2], m3 = pairs[3];
            Vector128<long> s0 = -pairShifts[0], s1 = -pairShifts[1], s2 = -pairShifts[2], s3 = -pairShifts[3];
            Vector128<ulong> keep = Vector128.Create(mask);
            nuint o0 = (nuint)offsets[0], o1 = (nuint)offsets[1], o2 = (nuint)offsets[2], o3 = (nuint)offsets[3];
            for (; i + 8 <= count && ((long)(i >> 3) * bitWidth) + reach <= source.Length; i += 8)
            {
                nuint at = (nuint)((i >> 3) * bitWidth);
                (AdvSimd.ShiftLogical(AdvSimd.Arm64.VectorTableLookup(Vector128.LoadUnsafe(ref from, at + o0), m0).AsUInt64(), s0) & keep).StoreUnsafe(ref to, (nuint)i);
                (AdvSimd.ShiftLogical(AdvSimd.Arm64.VectorTableLookup(Vector128.LoadUnsafe(ref from, at + o1), m1).AsUInt64(), s1) & keep).StoreUnsafe(ref to, (nuint)i + 2);
                (AdvSimd.ShiftLogical(AdvSimd.Arm64.VectorTableLookup(Vector128.LoadUnsafe(ref from, at + o2), m2).AsUInt64(), s2) & keep).StoreUnsafe(ref to, (nuint)i + 4);
                (AdvSimd.ShiftLogical(AdvSimd.Arm64.VectorTableLookup(Vector128.LoadUnsafe(ref from, at + o3), m3).AsUInt64(), s3) & keep).StoreUnsafe(ref to, (nuint)i + 6);
            }
        }

        return i;
    }

    /// <summary>
    /// Unpacks <c>destination.Length</c> deltas of <paramref name="bitWidth"/> bits, 1 to 57, and
    /// writes their running sum from <paramref name="last"/>, each delta raised by
    /// <paramref name="minimum"/>, wrapping: DELTA_BINARY_PACKED's INT64 miniblock in one pass, no
    /// delta stored between the unpack and the sum. Returns the last value written.
    /// </summary>
    /// <remarks>
    /// A value starts at most 7 bits into its first byte, so one 64-bit load holds it wherever eight
    /// bytes remain; a caller that passes the rest of its page keeps every value but the page's last
    /// few on that load.
    /// </remarks>
    internal static ulong UnpackSum64(ReadOnlySpan<byte> source, int bitWidth, ulong minimum, ulong last, Span<long> destination)
    {
        int count = destination.Length;
        if ((uint)(bitWidth - 1) > 56)
        {
            ThrowWidth(bitWidth, 57);
        }

        if (source.Length < PackedBytes(count, bitWidth))
        {
            ParquetThrow.Truncated("bit-packed run");
        }

        // Where vectors unpack the deltas, they are unpacked first, a block of eight at a time, then summed four a vector.
        if (Unpack64Vectors(source, bitWidth, MemoryMarshal.Cast<long, ulong>(destination)) is int unpacked && unpacked > 0)
        {
            Span<ulong> deltas = MemoryMarshal.Cast<long, ulong>(destination);
            if (unpacked < count)
            {
                Unpack64(source[(int)PackedBytes(unpacked, bitWidth)..], bitWidth, deltas[unpacked..]);
            }

            return DeltaBinaryPacked.RunningSums(deltas, minimum, last, destination);
        }

        ulong mask = (1UL << bitWidth) - 1;
        ref byte input = ref MemoryMarshal.GetReference(source);
        ref long output = ref MemoryMarshal.GetReference(destination);
        int i = 0;
        if (BitConverter.IsLittleEndian)
        {
            long limit = source.Length - 8;
            for (; i < count; i++)
            {
                long bit = (long)i * bitWidth;
                long at = bit >> 3;
                if (at > limit)
                {
                    break;
                }

                ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref input, (nint)at));
                last += minimum + ((word >> (int)(bit & 7)) & mask);
                Unsafe.Add(ref output, i) = (long)last;
            }
        }

        Span<byte> padded = stackalloc byte[8];
        for (; i < count; i++)
        {
            long bit = (long)i * bitWidth;
            ulong word = Word(source, (int)(bit >> 3), padded);
            last += minimum + ((word >> (int)(bit & 7)) & mask);
            Unsafe.Add(ref output, i) = (long)last;
        }

        return last;
    }

    /// <summary>
    /// Packs <c>values</c>, each below 2^<paramref name="bitWidth"/>, into
    /// <see cref="PackedBytes"/> bytes of <paramref name="destination"/>; the last byte's unused
    /// bits are zero. The destination's bytes past them may be written over: a caller that writes on
    /// after the packed values passes the rest of its buffer, so that vectors store whole blocks.
    /// </summary>
    internal static void Pack32(ReadOnlySpan<uint> values, int bitWidth, Span<byte> destination)
    {
        if ((uint)bitWidth > 32)
        {
            ThrowWidth(bitWidth, 32);
        }

        int bytes = (int)PackedBytes(values.Length, bitWidth);
        if (destination.Length < bytes)
        {
            throw new ArgumentException("The destination is shorter than the packed values.", nameof(destination));
        }

        if (bitWidth == 0)
        {
            return;
        }

        int vectored = Pack64Vectors(values, bitWidth, destination);
        if (vectored > 0)
        {
            values = values[vectored..];
            destination = destination[(int)PackedBytes(vectored, bitWidth)..];
        }

        // Fewer than 32 bits wait before each value, so that a value always fits the word: each
        // 32 bits filled go out in one store, and what is left a byte at a time.
        ulong buffer = 0;
        int filled = 0;
        int written = 0;
        foreach (uint value in values)
        {
            buffer |= (ulong)value << filled;
            filled += bitWidth;
            if (filled >= 32)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(destination[written..], (uint)buffer);
                written += sizeof(uint);
                buffer >>= 32;
                filled -= 32;
            }
        }

        for (; filled > 0; filled -= 8)
        {
            destination[written++] = (byte)buffer;
            buffer >>= 8;
        }
    }

    /// <summary>Packs byte-wide values of <paramref name="bitWidth"/> bits, 0 to 8: levels and small codes.</summary>
    internal static void Pack8(ReadOnlySpan<byte> values, int bitWidth, Span<byte> destination)
    {
        if ((uint)bitWidth > 8)
        {
            ThrowWidth(bitWidth, 8);
        }

        int count = values.Length;
        int bytes = (int)PackedBytes(count, bitWidth);
        if (destination.Length < bytes)
        {
            throw new ArgumentException("The destination is shorter than the packed values.", nameof(destination));
        }

        if (bitWidth == 0)
        {
            return;
        }

        int groups = count >> 3;
        int group = 0;
        if (Vorticity.Arrays.Kernels.FastBitDeposits.IsSupported && BitConverter.IsLittleEndian)
        {
            ulong lanes = 0x0101010101010101UL * ((1UL << bitWidth) - 1);
            ref byte input = ref MemoryMarshal.GetReference(values);
            Span<byte> word = stackalloc byte[8];
            for (; group < groups; group++)
            {
                ulong packed = Bmi2.X64.ParallelBitExtract(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref input, group * 8)), lanes);
                BinaryPrimitives.WriteUInt64LittleEndian(word, packed);
                word[..bitWidth].CopyTo(destination[(group * bitWidth)..]);
            }
        }

        ulong buffer = 0;
        int filled = 0;
        int written = group * bitWidth;
        for (int i = group * 8; i < count; i++)
        {
            buffer |= (ulong)values[i] << filled;
            filled += bitWidth;
            while (filled >= 8)
            {
                destination[written++] = (byte)buffer;
                buffer >>= 8;
                filled -= 8;
            }
        }

        if (filled > 0)
        {
            destination[written] = (byte)buffer;
        }
    }

    /// <summary>
    /// The values that AVX-512 VBMI packs, eight at a time into the <paramref name="bitWidth"/> bytes they take, 1 to 57
    /// bits: each lane shifted left by the bits its value starts into its first byte, then each byte of the block taken
    /// from the lanes whose values cover it, at most <c>8 / width + 2</c> of them, one byte permute each from the lanes and
    /// a zero vector, and their bytes or-ed. A block is stored whole, its 64 bytes past it written over by the next or by
    /// the scalar tail; the blocks stop where a store would pass the destination. The values packed, a multiple of eight,
    /// read eight at a time as 32-bit or 64-bit values, each masked to the width.
    /// </summary>
    private static int Pack64Vectors<T>(ReadOnlySpan<T> values, int bitWidth, Span<byte> destination)
        where T : unmanaged
    {
        int count = values.Length;
        if (!Avx512Vbmi.IsSupported || (uint)(bitWidth - 1) > 56 || count < 8 || destination.Length < 64)
        {
            return 0;
        }

        Vector512<byte>[] picks = Blocks8.Picks[bitWidth];
        Vector512<ulong> shifts = Blocks8.Shifts[bitWidth];
        Vector512<ulong> keep = Vector512.Create((1UL << bitWidth) - 1);
        Vector512<byte> p0 = picks[0];
        Vector512<byte> p1 = picks[1];
        ref T from = ref MemoryMarshal.GetReference(values);
        ref byte to = ref MemoryMarshal.GetReference(destination);
        int i = 0;
        for (; i + 8 <= count && ((long)(i >> 3) * bitWidth) + 64 <= destination.Length; i += 8)
        {
            Vector512<ulong> lanes = Unsafe.SizeOf<T>() == sizeof(uint)
                ? Avx512F.ConvertToVector512UInt64(Vector256.LoadUnsafe(ref Unsafe.As<T, uint>(ref Unsafe.Add(ref from, i))))
                : Vector512.LoadUnsafe(ref Unsafe.As<T, ulong>(ref Unsafe.Add(ref from, i)));
            Vector512<byte> placed = Avx512F.ShiftLeftLogicalVariable(lanes & keep, shifts).AsByte();
            Vector512<byte> block = Avx512Vbmi.PermuteVar64x8x2(placed, p0, Vector512<byte>.Zero) | Avx512Vbmi.PermuteVar64x8x2(placed, p1, Vector512<byte>.Zero);
            for (int k = 2; k < picks.Length; k++)
            {
                block |= Avx512Vbmi.PermuteVar64x8x2(placed, picks[k], Vector512<byte>.Zero);
            }

            block.StoreUnsafe(ref to, (nuint)((i >> 3) * bitWidth));
        }

        return i;
    }

    /// <summary>
    /// How a block of eight values of each width, 1 to 57, is unpacked and packed, made once for the vectors the machine
    /// has: the block's bytes take exactly the width's, and a value's eight bytes from the byte it starts in hold it,
    /// shifted by the bits it starts into that byte.
    /// </summary>
    private static class Blocks8
    {
        /// <summary>AVX-512 VBMI, by width: each lane's eight bytes, from the byte its value starts in.</summary>
        internal static readonly Vector512<byte>[] Index = new Vector512<byte>[58];

        /// <summary>AVX-512 VBMI, by width: the bits each lane's value starts into its first byte.</summary>
        internal static readonly Vector512<ulong>[] Shifts = new Vector512<ulong>[58];

        /// <summary>
        /// AVX-512 VBMI, by width: the rounds of a pack, in each, for every byte of the block, the byte of the next lane
        /// whose value covers it, or of the zero table past the lanes; at least two.
        /// </summary>
        internal static readonly Vector512<byte>[][] Picks = new Vector512<byte>[58][];

        /// <summary>
        /// AVX2 and AdvSimd, four by width: pair p, values 2p and 2p + 1, sixteen bytes from the byte the first starts in,
        /// its eight bytes first, then the second's, which starts at most eight bytes on.
        /// </summary>
        internal static readonly Vector128<byte>[] Pairs = new Vector128<byte>[58 * 4];

        /// <summary>AVX2 and AdvSimd, four by width: the bits each of the pair's values starts into its first byte.</summary>
        internal static readonly Vector128<long>[] PairShifts = new Vector128<long>[58 * 4];

        /// <summary>AVX2 and AdvSimd, four by width: the byte of the block each pair is loaded from.</summary>
        internal static readonly int[] Offsets = new int[58 * 4];

        static Blocks8()
        {
            Span<byte> bytes = stackalloc byte[64];
            Span<ulong> counts = stackalloc ulong[8];
            for (int width = 1; width <= 57; width++)
            {
                for (int lane = 0; lane < 8; lane++)
                {
                    int bit = lane * width;
                    counts[lane] = (ulong)(bit & 7);
                    for (int k = 0; k < 8; k++)
                    {
                        bytes[(lane * 8) + k] = (byte)((bit >> 3) + k);
                    }
                }

                Index[width] = Vector512.Create<byte>(bytes);
                Shifts[width] = Vector512.Create<ulong>(counts);
                Picks[width] = PackRounds(width);
                for (int p = 0; p < 4; p++)
                {
                    int first = 2 * p * width;
                    int second = first + width;
                    Offsets[(width * 4) + p] = first >> 3;
                    PairShifts[(width * 4) + p] = Vector128.Create((long)(first & 7), second & 7);
                    for (int k = 0; k < 8; k++)
                    {
                        bytes[k] = (byte)k;
                        bytes[8 + k] = (byte)((second >> 3) - (first >> 3) + k);
                    }

                    Pairs[(width * 4) + p] = Vector128.Create<byte>(bytes[..16]);
                }
            }
        }

        private static Vector512<byte>[] PackRounds(int width)
        {
            Span<byte> picks = stackalloc byte[9 * 64];
            picks.Fill(64);
            int rounds = 2;
            for (int b = 0; b < width; b++)
            {
                int k = 0;
                for (int lane = 0; lane < 8; lane++)
                {
                    int first = (lane * width) >> 3;
                    int last = (((lane + 1) * width) - 1) >> 3;
                    if (b >= first && b <= last)
                    {
                        picks[(k * 64) + b] = (byte)((lane * 8) + b - first);
                        k++;
                    }
                }

                rounds = Math.Max(rounds, k);
            }

            Vector512<byte>[] made = new Vector512<byte>[rounds];
            for (int k = 0; k < rounds; k++)
            {
                made[k] = Vector512.Create<byte>(picks.Slice(k * 64, 64));
            }

            return made;
        }
    }

    /// <summary>
    /// Packs values of <paramref name="bitWidth"/> bits, 0 to 64, as <see cref="Pack32"/> does, the destination's bytes
    /// past them written over as it may.
    /// </summary>
    internal static void Pack64(ReadOnlySpan<ulong> values, int bitWidth, Span<byte> destination)
    {
        if ((uint)bitWidth > 64)
        {
            ThrowWidth(bitWidth, 64);
        }

        int bytes = (int)PackedBytes(values.Length, bitWidth);
        if (destination.Length < bytes)
        {
            throw new ArgumentException("The destination is shorter than the packed values.", nameof(destination));
        }

        if (bitWidth == 0)
        {
            return;
        }

        // Blocks of eight in vectors where the machine has them; the rest from where they stopped.
        int packed = Pack64Vectors(values, bitWidth, destination);
        if (packed > 0)
        {
            values = values[packed..];
            destination = destination[(int)PackedBytes(packed, bitWidth)..];
        }

        // Fewer than 64 bits wait before each value: what fills the word goes out in one store, and
        // the value's bits past it start the next.
        ulong buffer = 0;
        int filled = 0;
        int written = 0;
        ulong mask = bitWidth == 64 ? ulong.MaxValue : (1UL << bitWidth) - 1;
        foreach (ulong raw in values)
        {
            ulong value = raw & mask;
            buffer |= value << filled;
            filled += bitWidth;
            if (filled >= 64)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(destination[written..], buffer);
                written += sizeof(ulong);
                filled -= 64;

                // The bits of the value that did not fit; none when it ended the word.
                int spent = bitWidth - filled;
                buffer = spent == 64 ? 0 : value >> spent;
            }
        }

        for (; filled > 0; filled -= 8)
        {
            destination[written++] = (byte)buffer;
            buffer >>= 8;
        }
    }

    /// <summary>The 64 bits at <paramref name="at"/>, read through a zero-padded copy where fewer remain.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Word(ReadOnlySpan<byte> source, int at, Span<byte> padded)
    {
        if (source.Length - at >= 8)
        {
            return BinaryPrimitives.ReadUInt64LittleEndian(source[at..]);
        }

        padded.Clear();
        source[at..].CopyTo(padded);
        return BinaryPrimitives.ReadUInt64LittleEndian(padded);
    }

    /// <summary>The scalar path from value <paramref name="start"/>: a 64-bit word per value, the tail through a padded copy.</summary>
    private static void Unpack32Scalar(ReadOnlySpan<byte> source, int bitWidth, Span<uint> destination, int start)
    {
        int count = destination.Length;
        ulong mask = (1UL << bitWidth) - 1;
        ref byte input = ref MemoryMarshal.GetReference(source);
        ref uint output = ref MemoryMarshal.GetReference(destination);
        int i = start;
        if (BitConverter.IsLittleEndian)
        {
            // A value of at most 32 bits starting at most 7 bits into a byte lies in the 8 bytes
            // from that byte.
            long limit = source.Length - 8;
            for (; i < count; i++)
            {
                long bit = (long)i * bitWidth;
                long at = bit >> 3;
                if (at > limit)
                {
                    break;
                }

                ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref input, (nint)at));
                Unsafe.Add(ref output, i) = (uint)((word >> (int)(bit & 7)) & mask);
            }
        }

        Span<byte> padded = stackalloc byte[8];
        for (; i < count; i++)
        {
            long bit = (long)i * bitWidth;
            int at = (int)(bit >> 3);
            ulong word = Word(source, at, padded);
            Unsafe.Add(ref output, i) = (uint)((word >> (int)(bit & 7)) & mask);
        }
    }

    /// <summary>
    /// Sixteen values a step: a 64-byte load spans two groups, a byte permute moves each value's four
    /// bytes into its lane, and a variable shift and a mask finish it. Returns the values done.
    /// </summary>
    private static unsafe int Unpack32Avx512(ReadOnlySpan<byte> source, int bitWidth, Span<uint> destination)
    {
        int steps = destination.Length >> 4;
        if (steps == 0)
        {
            return 0;
        }

        Vector512<byte> permute = Vector512.Create(Tables512.Permute[bitWidth]);
        Vector512<uint> shifts = Vector512.Create(Tables512.Shifts[bitWidth]);
        Vector512<uint> mask = Vector512.Create((1u << bitWidth) - 1);
        int stride = 2 * bitWidth;
        int last = source.Length - 64;
        int step = 0;
        fixed (byte* input = source)
        fixed (uint* output = destination)
        {
            for (; step < steps && step * stride <= last; step++)
            {
                Vector512<byte> bytes = Vector512.Load(input + step * stride);
                Vector512<uint> lanes = Avx512Vbmi.PermuteVar64x8(bytes, permute).AsUInt32();
                Vector512<uint> values = Avx512F.ShiftRightLogicalVariable(lanes, shifts) & mask;
                values.Store(output + (step << 4));
            }
        }

        return step << 4;
    }

    /// <summary>
    /// Eight values a step, one group: each 128-bit half loads the bytes of four values, a shuffle
    /// moves each value's four bytes into its lane, and a variable shift and a mask finish it.
    /// </summary>
    private static unsafe int Unpack32Avx2(ReadOnlySpan<byte> source, int bitWidth, Span<uint> destination)
    {
        int steps = destination.Length >> 3;
        if (steps == 0)
        {
            return 0;
        }

        Vector256<byte> shuffle = Vector256.Create(Tables256.Shuffle[bitWidth]);
        Vector256<uint> shifts = Vector256.Create(Tables256.Shifts[bitWidth]);
        Vector256<uint> mask = Vector256.Create((1u << bitWidth) - 1);
        int upper = (4 * bitWidth) >> 3;
        int last = source.Length - (upper + 16);
        int step = 0;
        fixed (byte* input = source)
        fixed (uint* output = destination)
        {
            for (; step < steps && step * bitWidth <= last; step++)
            {
                byte* group = input + step * bitWidth;
                Vector256<byte> bytes = Vector256.Create(Vector128.Load(group), Vector128.Load(group + upper));
                Vector256<uint> lanes = Avx2.Shuffle(bytes, shuffle).AsUInt32();
                Vector256<uint> values = Avx2.ShiftRightLogicalVariable(lanes, shifts) & mask;
                values.Store(output + (step << 3));
            }
        }

        return step << 3;
    }

    /// <summary>The same as the AVX2 path, a 128-bit table lookup and a negative shift per half group.</summary>
    private static unsafe int Unpack32Neon(ReadOnlySpan<byte> source, int bitWidth, Span<uint> destination)
    {
        int steps = destination.Length >> 3;
        if (steps == 0)
        {
            return 0;
        }

        Vector128<byte> lowLookup = Vector128.Create(Tables256.Shuffle[bitWidth], 0);
        Vector128<byte> highLookup = Vector128.Create(Tables256.Shuffle[bitWidth], 16);
        Vector128<int> lowShifts = -Vector128.Create(Tables256.Shifts[bitWidth], 0).AsInt32();
        Vector128<int> highShifts = -Vector128.Create(Tables256.Shifts[bitWidth], 4).AsInt32();
        Vector128<uint> mask = Vector128.Create((1u << bitWidth) - 1);
        int upper = (4 * bitWidth) >> 3;
        int last = source.Length - (upper + 16);
        int step = 0;
        fixed (byte* input = source)
        fixed (uint* output = destination)
        {
            for (; step < steps && step * bitWidth <= last; step++)
            {
                byte* group = input + step * bitWidth;
                Vector128<uint> low = AdvSimd.Arm64.VectorTableLookup(Vector128.Load(group), lowLookup).AsUInt32();
                Vector128<uint> high = AdvSimd.Arm64.VectorTableLookup(Vector128.Load(group + upper), highLookup).AsUInt32();
                (AdvSimd.ShiftLogical(low, lowShifts) & mask).Store(output + (step << 3));
                (AdvSimd.ShiftLogical(high, highShifts) & mask).Store(output + (step << 3) + 4);
            }
        }

        return step << 3;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowWidth(int bitWidth, int most) =>
        throw new ParquetFormatException($"A bit width of {bitWidth} passes the {most} bits the values hold.");

    /// <summary>
    /// The AVX2 and NEON tables, per width up to <see cref="VectorWidth32"/>: for each of a group's
    /// eight values, the four bytes its bits lie in, counted from the start of its half (values 0
    /// to 3 from the group's first byte, 4 to 7 from byte <c>(4 × width) / 8</c>), and the shift
    /// that brings its first bit down to bit 0.
    /// </summary>
    private static class Tables256
    {
        internal static readonly byte[][] Shuffle = new byte[VectorWidth32 + 1][];
        internal static readonly uint[][] Shifts = new uint[VectorWidth32 + 1][];

        static Tables256()
        {
            for (int width = 0; width <= VectorWidth32; width++)
            {
                byte[] shuffle = new byte[32];
                uint[] shifts = new uint[8];
                int upper = (4 * width) >> 3;
                for (int j = 0; j < 8; j++)
                {
                    int bit = j * width;
                    int start = (bit >> 3) - (j < 4 ? 0 : upper);
                    for (int b = 0; b < 4; b++)
                    {
                        shuffle[j * 4 + b] = (byte)(start + b);
                    }

                    shifts[j] = (uint)(bit & 7);
                }

                Shuffle[width] = shuffle;
                Shifts[width] = shifts;
            }
        }
    }

    /// <summary>
    /// Per width up to 7, the AVX-512 tables of values unpacked a byte each: the eight bytes from each group's first, a group
    /// a 64-bit lane, and the bit each value starts at in its lane.
    /// </summary>
    private static class Bytes512
    {
        internal static readonly Vector512<byte>[] Index = new Vector512<byte>[8];
        internal static readonly Vector512<byte>[] Shifts = new Vector512<byte>[8];

        static Bytes512()
        {
            byte[] index = new byte[64];
            byte[] shifts = new byte[64];
            for (int width = 1; width < 8; width++)
            {
                for (int i = 0; i < 64; i++)
                {
                    index[i] = (byte)(((i >> 3) * width) + (i & 7));
                    shifts[i] = (byte)((i & 7) * width);
                }

                Index[width] = Vector512.Create(index);
                Shifts[width] = Vector512.Create(shifts);
            }
        }
    }

    /// <summary>
    /// Per width up to 7, two tables of eight values each: the two bytes from the one each value starts in, and the power of
    /// two that brings its first bit to bit 8.
    /// </summary>
    private static class Bytes128
    {
        internal static readonly Vector128<byte>[] Index = new Vector128<byte>[16];
        internal static readonly Vector128<ushort>[] Scale = new Vector128<ushort>[16];

        static Bytes128()
        {
            byte[] index = new byte[16];
            ushort[] scale = new ushort[8];
            for (int table = 2; table < 16; table++)
            {
                for (int j = 0; j < 8; j++)
                {
                    int bit = (((table & 1) * 8) + j) * (table >> 1);
                    index[2 * j] = (byte)(bit >> 3);
                    index[(2 * j) + 1] = (byte)((bit >> 3) + 1);
                    scale[j] = (ushort)(1 << (8 - (bit & 7)));
                }

                Index[table] = Vector128.Create(index);
                Scale[table] = Vector128.Create(scale);
            }
        }
    }

    /// <summary>The AVX-512 tables: sixteen values, two groups, each value's four bytes counted from the first group's start.</summary>
    private static class Tables512
    {
        internal static readonly byte[][] Permute = new byte[VectorWidth32 + 1][];
        internal static readonly uint[][] Shifts = new uint[VectorWidth32 + 1][];

        static Tables512()
        {
            for (int width = 0; width <= VectorWidth32; width++)
            {
                byte[] permute = new byte[64];
                uint[] shifts = new uint[16];
                for (int j = 0; j < 16; j++)
                {
                    int bit = j * width;
                    for (int b = 0; b < 4; b++)
                    {
                        permute[j * 4 + b] = (byte)((bit >> 3) + b);
                    }

                    shifts[j] = (uint)(bit & 7);
                }

                Permute[width] = permute;
                Shifts[width] = shifts;
            }
        }
    }
}
