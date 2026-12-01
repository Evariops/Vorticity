using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Serialization;

namespace Vorticity.Parquet.Encodings;

/// <summary>
/// DELTA_BINARY_PACKED, read and written: a header of the block size, the miniblocks per block, the
/// value count and the first value, then blocks of a zigzag minimum delta, a width per miniblock,
/// and the miniblocks' deltas less that minimum, bit-packed at their width.
/// </summary>
/// <remarks>
/// <para>
/// Arithmetic is two's complement and wraps, as the standard asks, so that any sequence of the type
/// round-trips. A miniblock is unpacked whole by <see cref="BitPacking"/>'s kernels, then summed;
/// the bytes of the last miniblock are the full miniblock's, padding included, and a block's
/// miniblocks past the last value have no bytes at all.
/// </para>
/// <para>
/// The writer cuts blocks of 128 values in four miniblocks of 32, their deltas taken and their widths
/// found a vector at a time, and prices an encoding exactly: <see cref="Size32"/> and
/// <see cref="Size64"/> walk the same blocks <see cref="Encode32"/> and <see cref="Encode64"/> write, and
/// a writer that expects to keep the encoding writes it into room for <see cref="MaxSize32"/> instead.
/// </para>
/// </remarks>
[SkipLocalsInit]
internal static class DeltaBinaryPacked
{
    /// <summary>The values of a block the writer cuts.</summary>
    internal const int BlockValues = 128;

    /// <summary>The miniblocks of a block the writer cuts.</summary>
    internal const int MiniblocksPerBlock = 4;

    private const int MiniblockValues = BlockValues / MiniblocksPerBlock;

    /// <summary>The largest miniblock a reader decodes: a forged one is refused before it sizes a buffer.</summary>
    private const int MaxMiniblockValues = 1 << 16;

    /// <summary>An encoding's header.</summary>
    /// <param name="BlockValues">Values per block.</param>
    /// <param name="Miniblocks">Miniblocks per block.</param>
    /// <param name="Count">The values encoded.</param>
    /// <param name="First">The first value.</param>
    /// <param name="Length">The header's bytes.</param>
    internal readonly record struct Header(int BlockValues, int Miniblocks, int Count, long First, int Length);

    /// <summary>Reads an encoding's header, checking the shape the standard requires of its blocks.</summary>
    internal static Header ReadHeader(ReadOnlySpan<byte> data)
    {
        int position = 0;
        uint block = Varint.Read32<Errors>(data, ref position);
        uint miniblocks = Varint.Read32<Errors>(data, ref position);
        uint count = Varint.Read32<Errors>(data, ref position);
        long first = Varint.ZigZagDecode64(Varint.Read64<Errors>(data, ref position));
        if (block == 0 || block > int.MaxValue || block % 128 != 0 || miniblocks == 0 || block % miniblocks != 0
            || (block / miniblocks) % 32 != 0 || block / miniblocks > MaxMiniblockValues)
        {
            ParquetThrow.Format($"A DELTA_BINARY_PACKED header declares blocks of {block} values in {miniblocks} miniblocks, which the standard does not allow.");
        }

        if (count > int.MaxValue)
        {
            ParquetThrow.Format($"A DELTA_BINARY_PACKED header declares {count} values.");
        }

        return new Header((int)block, (int)miniblocks, (int)count, first, position);
    }

    /// <summary>
    /// The values of a miniblock: each of <paramref name="deltas"/> and <paramref name="minimum"/> added to the value before,
    /// from <paramref name="last"/>, into <paramref name="destination"/>; the last value. Eight a vector where vectors are
    /// the machine's, their prefix sums in three shifted adds and the last of the eight carried.
    /// </summary>
    internal static uint RunningSums(ReadOnlySpan<uint> deltas, uint minimum, uint last, Span<int> destination)
    {
        int i = 0;
        ref uint delta = ref MemoryMarshal.GetReference(deltas);
        ref int into = ref MemoryMarshal.GetReference(destination);
        if (Vector256.IsHardwareAccelerated && deltas.Length >= Vector256<uint>.Count)
        {
            Vector256<uint> carry = Vector256.Create(last);
            Vector256<uint> step = Vector256.Create(minimum);
            Vector256<uint> one = Vector256.Create(0u, ~0u, ~0u, ~0u, ~0u, ~0u, ~0u, ~0u);
            Vector256<uint> two = Vector256.Create(0u, 0u, ~0u, ~0u, ~0u, ~0u, ~0u, ~0u);
            Vector256<uint> four = Vector256.Create(0u, 0u, 0u, 0u, ~0u, ~0u, ~0u, ~0u);
            for (; i <= deltas.Length - Vector256<uint>.Count; i += Vector256<uint>.Count)
            {
                Vector256<uint> x = Vector256.LoadUnsafe(ref delta, (nuint)i) + step;
                x += Vector256.Shuffle(x, Vector256.Create(0u, 0, 1, 2, 3, 4, 5, 6)) & one;
                x += Vector256.Shuffle(x, Vector256.Create(0u, 0, 0, 1, 2, 3, 4, 5)) & two;
                x += Vector256.Shuffle(x, Vector256.Create(0u, 0, 0, 0, 0, 1, 2, 3)) & four;
                x += carry;
                x.AsInt32().StoreUnsafe(ref into, (nuint)i);
                carry = Vector256.Shuffle(x, Vector256.Create(7u));
            }

            last = carry.ToScalar();
        }
        else if (Vector128.IsHardwareAccelerated && deltas.Length >= Vector128<uint>.Count)
        {
            // Four a vector, as ARM64's are.
            Vector128<uint> carry = Vector128.Create(last);
            Vector128<uint> step = Vector128.Create(minimum);
            Vector128<uint> one = Vector128.Create(0u, ~0u, ~0u, ~0u);
            Vector128<uint> two = Vector128.Create(0u, 0u, ~0u, ~0u);
            for (; i <= deltas.Length - Vector128<uint>.Count; i += Vector128<uint>.Count)
            {
                Vector128<uint> x = Vector128.LoadUnsafe(ref delta, (nuint)i) + step;
                x += Vector128.Shuffle(x, Vector128.Create(0u, 0, 1, 2)) & one;
                x += Vector128.Shuffle(x, Vector128.Create(0u, 0, 0, 1)) & two;
                x += carry;
                x.AsInt32().StoreUnsafe(ref into, (nuint)i);
                carry = Vector128.Shuffle(x, Vector128.Create(3u));
            }

            last = carry.ToScalar();
        }

        for (; i < deltas.Length; i++)
        {
            last += minimum + Unsafe.Add(ref delta, i);
            Unsafe.Add(ref into, i) = (int)last;
        }

        return last;
    }

    /// <summary>
    /// <see cref="RunningSums(ReadOnlySpan{uint}, uint, uint, Span{int})"/> of 64-bit values, eight a vector where 512-bit
    /// vectors are the machine's, else four: the sum carried from one vector to the next is the only chain.
    /// </summary>
    internal static ulong RunningSums(ReadOnlySpan<ulong> deltas, ulong minimum, ulong last, Span<long> destination)
    {
        int i = 0;
        ref ulong delta = ref MemoryMarshal.GetReference(deltas);
        ref long into = ref MemoryMarshal.GetReference(destination);
        if (Vector512.IsHardwareAccelerated && deltas.Length >= Vector512<ulong>.Count)
        {
            Vector512<ulong> carry = Vector512.Create(last);
            Vector512<ulong> step = Vector512.Create(minimum);
            Vector512<ulong> one = Vector512.Create(0UL, ~0UL, ~0UL, ~0UL, ~0UL, ~0UL, ~0UL, ~0UL);
            Vector512<ulong> two = Vector512.Create(0UL, 0UL, ~0UL, ~0UL, ~0UL, ~0UL, ~0UL, ~0UL);
            Vector512<ulong> four = Vector512.Create(0UL, 0UL, 0UL, 0UL, ~0UL, ~0UL, ~0UL, ~0UL);
            for (; i <= deltas.Length - Vector512<ulong>.Count; i += Vector512<ulong>.Count)
            {
                Vector512<ulong> x = Vector512.LoadUnsafe(ref delta, (nuint)i) + step;
                x += Vector512.Shuffle(x, Vector512.Create(0UL, 0, 1, 2, 3, 4, 5, 6)) & one;
                x += Vector512.Shuffle(x, Vector512.Create(0UL, 0, 0, 1, 2, 3, 4, 5)) & two;
                x += Vector512.Shuffle(x, Vector512.Create(0UL, 0, 0, 0, 0, 1, 2, 3)) & four;
                x += carry;
                x.AsInt64().StoreUnsafe(ref into, (nuint)i);
                carry = Vector512.Shuffle(x, Vector512.Create(7UL));
            }

            last = carry.ToScalar();
        }

        if (Vector256.IsHardwareAccelerated && deltas.Length - i >= Vector256<ulong>.Count)
        {
            Vector256<ulong> carry = Vector256.Create(last);
            Vector256<ulong> step = Vector256.Create(minimum);
            Vector256<ulong> one = Vector256.Create(0UL, ~0UL, ~0UL, ~0UL);
            Vector256<ulong> two = Vector256.Create(0UL, 0UL, ~0UL, ~0UL);
            for (; i <= deltas.Length - Vector256<ulong>.Count; i += Vector256<ulong>.Count)
            {
                Vector256<ulong> x = Vector256.LoadUnsafe(ref delta, (nuint)i) + step;
                x += Vector256.Shuffle(x, Vector256.Create(0UL, 0, 1, 2)) & one;
                x += Vector256.Shuffle(x, Vector256.Create(0UL, 0, 0, 1)) & two;
                x += carry;
                x.AsInt64().StoreUnsafe(ref into, (nuint)i);
                carry = Vector256.Shuffle(x, Vector256.Create(3UL));
            }

            last = carry.ToScalar();
        }

        for (; i < deltas.Length; i++)
        {
            last += minimum + Unsafe.Add(ref delta, i);
            Unsafe.Add(ref into, i) = (long)last;
        }

        return last;
    }

    /// <summary>Decodes INT32 values into all of <paramref name="destination"/>; the bytes the encoding took.</summary>
    /// <exception cref="ParquetFormatException">The encoding is malformed, or holds another number of values.</exception>
    internal static int Decode32(ReadOnlySpan<byte> data, Span<int> destination)
    {
        Header header = ReadHeader(data);
        RequireCount(header, destination.Length);
        if (header.Count == 0)
        {
            return header.Length;
        }

        int perMiniblock = header.BlockValues / header.Miniblocks;
        if (perMiniblock <= 256)
        {
            return Blocks32(data, destination, header, stackalloc uint[256]);
        }

        // A miniblock longer than writers cut: its deltas in a rented block, which a decode that
        // throws leaves to the collector.
        Block<uint> rented = Blocks.Rent<uint>(perMiniblock);
        int length = Blocks32(data, destination, header, rented);
        Blocks.Return(rented);
        return length;
    }

    /// <summary>
    /// The blocks of an INT32 encoding. No handler surrounds the loop, so that the running value
    /// stays in a register rather than being written through to the frame at every add.
    /// </summary>
    private static int Blocks32(ReadOnlySpan<byte> data, Span<int> destination, Header header, Span<uint> deltas)
    {
        int perMiniblock = header.BlockValues / header.Miniblocks;
        {
            int position = header.Length;
            uint last = (uint)header.First;
            destination[0] = (int)last;
            int done = 1;
            while (done < header.Count)
            {
                uint minimum = (uint)Varint.ZigZagDecode64(Varint.Read64<Errors>(data, ref position));
                ReadOnlySpan<byte> widths = Take(data, ref position, header.Miniblocks);
                if (!widths.ContainsAnyExcept((byte)0))
                {
                    // Every delta of the block is its minimum: the block is a progression, written
                    // at once.
                    int run = Math.Min(header.BlockValues, header.Count - done);
                    Progression.Fill(MemoryMarshal.Cast<int, uint>(destination.Slice(done, run)), last + minimum, minimum);
                    last += minimum * (uint)run;
                    done += run;
                    continue;
                }

                for (int m = 0; m < header.Miniblocks && done < header.Count; m++)
                {
                    int width = widths[m];
                    if (width > 32)
                    {
                        ParquetThrow.Format($"A DELTA_BINARY_PACKED miniblock of INT32 values is {width} bits wide.");
                    }

                    int bytes = perMiniblock / 8 * width;
                    if (bytes > data.Length - position)
                    {
                        ParquetThrow.Truncated("DELTA_BINARY_PACKED block");
                    }

                    int take = Math.Min(perMiniblock, header.Count - done);
                    ref int into = ref MemoryMarshal.GetReference(destination.Slice(done, take));
                    if (width == 0)
                    {
                        // Every delta is the minimum: a progression.
                        Progression.Fill(MemoryMarshal.Cast<int, uint>(destination.Slice(done, take)), last + minimum, minimum);
                        last += minimum * (uint)take;
                    }
                    else
                    {
                        // The kernel is given the rest of the page, so that its wide loads stay on
                        // their fast path past the miniblock's last byte.
                        Span<uint> block = deltas[..take];
                        BitPacking.Unpack32(data[position..], width, block);
                        last = RunningSums(block, minimum, last, destination.Slice(done, take));
                    }

                    position += bytes;
                    done += take;
                }
            }

            return position;
        }
    }

    /// <summary>Decodes INT64 values into all of <paramref name="destination"/>; the bytes the encoding took.</summary>
    /// <exception cref="ParquetFormatException">The encoding is malformed, or holds another number of values.</exception>
    internal static int Decode64(ReadOnlySpan<byte> data, Span<long> destination)
    {
        Header header = ReadHeader(data);
        RequireCount(header, destination.Length);
        if (header.Count == 0)
        {
            return header.Length;
        }

        int perMiniblock = header.BlockValues / header.Miniblocks;
        if (perMiniblock <= 256)
        {
            return Blocks64(data, destination, header, stackalloc ulong[256]);
        }

        Block<ulong> rented = Blocks.Rent<ulong>(perMiniblock);
        int length = Blocks64(data, destination, header, rented);
        Blocks.Return(rented);
        return length;
    }

    /// <summary>The blocks of an INT64 encoding, as <see cref="Blocks32"/> walks an INT32 one's.</summary>
    private static int Blocks64(ReadOnlySpan<byte> data, Span<long> destination, Header header, Span<ulong> deltas)
    {
        int perMiniblock = header.BlockValues / header.Miniblocks;
        {
            int position = header.Length;
            ulong last = (ulong)header.First;
            destination[0] = (long)last;
            int done = 1;
            while (done < header.Count)
            {
                ulong minimum = (ulong)Varint.ZigZagDecode64(Varint.Read64<Errors>(data, ref position));
                ReadOnlySpan<byte> widths = Take(data, ref position, header.Miniblocks);
                if (!widths.ContainsAnyExcept((byte)0))
                {
                    // Every delta of the block is its minimum: the block is a progression, written
                    // at once.
                    int run = Math.Min(header.BlockValues, header.Count - done);
                    Progression.Fill(MemoryMarshal.Cast<long, ulong>(destination.Slice(done, run)), last + minimum, minimum);
                    last += minimum * (ulong)run;
                    done += run;
                    continue;
                }

                for (int m = 0; m < header.Miniblocks && done < header.Count; m++)
                {
                    int width = widths[m];
                    if (width > 64)
                    {
                        ParquetThrow.Format($"A DELTA_BINARY_PACKED miniblock of INT64 values is {width} bits wide.");
                    }

                    int bytes = perMiniblock / 8 * width;
                    if (bytes > data.Length - position)
                    {
                        ParquetThrow.Truncated("DELTA_BINARY_PACKED block");
                    }

                    int take = Math.Min(perMiniblock, header.Count - done);
                    Span<long> into = destination.Slice(done, take);
                    if (width == 0)
                    {
                        // Every delta is the minimum: a progression.
                        Progression.Fill(MemoryMarshal.Cast<long, ulong>(into), last + minimum, minimum);
                        last += minimum * (ulong)take;
                    }
                    else if (width <= 57)
                    {
                        // Unpacked and summed in one pass, over the rest of the page so that every
                        // load but the page's last few is one 64-bit word.
                        last = BitPacking.UnpackSum64(data[position..], width, minimum, last, into);
                    }
                    else
                    {
                        Span<ulong> block = deltas[..take];
                        BitPacking.Unpack64(data[position..], width, block);
                        last = RunningSums(block, minimum, last, into);
                    }

                    position += bytes;
                    done += take;
                }
            }

            return position;
        }
    }

    /// <summary>The most bytes <see cref="Encode32"/> writes for <paramref name="count"/> values: every miniblock 32 bits wide.</summary>
    internal static int MaxSize32(int count) => MaxSize(count, sizeof(int));

    /// <summary>The most bytes <see cref="Encode64"/> writes for <paramref name="count"/> values: every miniblock 64 bits wide.</summary>
    internal static int MaxSize64(int count) => MaxSize(count, sizeof(long));

    /// <summary>The bytes <see cref="Encode32"/> writes for <paramref name="values"/>.</summary>
    internal static int Size32(ReadOnlySpan<int> values)
    {
        Output output = new(default, measure: true);
        Write32(values, ref output);
        return output.Position;
    }

    /// <summary>Encodes <paramref name="values"/> into <paramref name="destination"/>, which holds <see cref="Size32"/>; the bytes written.</summary>
    internal static int Encode32(ReadOnlySpan<int> values, Span<byte> destination)
    {
        Output output = new(destination, measure: false);
        Write32(values, ref output);
        return output.Position;
    }

    /// <summary>The bytes <see cref="Encode64"/> writes for <paramref name="values"/>.</summary>
    internal static int Size64(ReadOnlySpan<long> values)
    {
        Output output = new(default, measure: true);
        Write64(values, ref output);
        return output.Position;
    }

    /// <summary>Encodes <paramref name="values"/> into <paramref name="destination"/>, which holds <see cref="Size64"/>; the bytes written.</summary>
    internal static int Encode64(ReadOnlySpan<long> values, Span<byte> destination)
    {
        Output output = new(destination, measure: false);
        Write64(values, ref output);
        return output.Position;
    }

    /// <summary>
    /// A header of four varints, the first value's of ten bytes at most, then per block a minimum of
    /// ten, a width a miniblock, and every delta at the type's full width.
    /// </summary>
    private static int MaxSize(int count, int width)
    {
        int blocks = (Math.Max(count - 1, 0) + BlockValues - 1) / BlockValues;
        return 5 + 5 + 5 + 10 + (blocks * (10 + MiniblocksPerBlock + (BlockValues * width)));
    }

    private static void Write32(ReadOnlySpan<int> values, ref Output output)
    {
        output.Varint(BlockValues);
        output.Varint(MiniblocksPerBlock);
        output.Varint((uint)values.Length);
        output.Varint(Varint.ZigZagEncode64(values.IsEmpty ? 0 : values[0]));
        Span<uint> deltas = stackalloc uint[BlockValues];
        Span<byte> widths = stackalloc byte[MiniblocksPerBlock];
        for (int start = 1; start < values.Length; start += BlockValues)
        {
            int count = Math.Min(BlockValues, values.Length - start);

            // The deltas wrap, and so does their distance from the least of them.
            int minimum = Deltas(values.Slice(start - 1, count + 1), deltas);
            output.Varint(Varint.ZigZagEncode64(minimum));
            Widths(deltas, count, (uint)minimum, widths);
            output.Bytes(widths);
            for (int m = 0; m * MiniblockValues < count; m++)
            {
                // A short last miniblock is padded with zeroes to its full length.
                Span<uint> block = deltas.Slice(m * MiniblockValues, MiniblockValues);
                block[Math.Min(MiniblockValues, count - (m * MiniblockValues))..].Clear();
                output.Pack32(block, widths[m]);
            }
        }
    }

    private static void Write64(ReadOnlySpan<long> values, ref Output output)
    {
        output.Varint(BlockValues);
        output.Varint(MiniblocksPerBlock);
        output.Varint((uint)values.Length);
        output.Varint(Varint.ZigZagEncode64(values.IsEmpty ? 0 : values[0]));
        Span<ulong> deltas = stackalloc ulong[BlockValues];
        Span<byte> widths = stackalloc byte[MiniblocksPerBlock];
        for (int start = 1; start < values.Length; start += BlockValues)
        {
            int count = Math.Min(BlockValues, values.Length - start);
            long minimum = Deltas(values.Slice(start - 1, count + 1), deltas);
            output.Varint(Varint.ZigZagEncode64(minimum));
            Widths(deltas, count, (ulong)minimum, widths);
            output.Bytes(widths);
            for (int m = 0; m * MiniblockValues < count; m++)
            {
                Span<ulong> block = deltas.Slice(m * MiniblockValues, MiniblockValues);
                block[Math.Min(MiniblockValues, count - (m * MiniblockValues))..].Clear();
                output.Pack64(block, widths[m]);
            }
        }
    }

    /// <summary>
    /// The deltas of <paramref name="values"/>, each from the one before it and wrapping, into
    /// <paramref name="deltas"/>, one fewer than the values; the least of them. A vector of values
    /// less the same vector loaded a value earlier, the minimum by lanes.
    /// </summary>
    private static int Deltas(ReadOnlySpan<int> values, Span<uint> deltas) =>
        DeltasOf(values, MemoryMarshal.Cast<uint, int>(deltas));

    /// <inheritdoc cref="Deltas(ReadOnlySpan{int}, Span{uint})"/>
    private static long Deltas(ReadOnlySpan<long> values, Span<ulong> deltas) =>
        DeltasOf(values, MemoryMarshal.Cast<ulong, long>(deltas));

    /// <summary>
    /// <see cref="Deltas(ReadOnlySpan{int}, Span{uint})"/> of either width, in 256-bit vectors, or 128-bit ones where
    /// those are the machine's widest: a 256-bit vector alone left ARM64, whose widest are 128 bits, a value at a time.
    /// </summary>
    private static T DeltasOf<T>(ReadOnlySpan<T> values, Span<T> deltas)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        int count = values.Length - 1;
        T minimum = T.MaxValue;
        int i = 0;
        ref T value = ref MemoryMarshal.GetReference(values);
        ref T delta = ref MemoryMarshal.GetReference(deltas);
        if (Vector256.IsHardwareAccelerated && count >= Vector256<T>.Count)
        {
            Vector256<T> least = Vector256.Create(T.MaxValue);
            for (; i <= count - Vector256<T>.Count; i += Vector256<T>.Count)
            {
                Vector256<T> step = Vector256.LoadUnsafe(ref value, (nuint)(i + 1)) - Vector256.LoadUnsafe(ref value, (nuint)i);
                step.StoreUnsafe(ref delta, (nuint)i);
                least = Vector256.Min(least, step);
            }

            for (int lane = 0; lane < Vector256<T>.Count; lane++)
            {
                minimum = T.Min(minimum, least.GetElement(lane));
            }
        }
        else if (Vector128.IsHardwareAccelerated && count >= Vector128<T>.Count)
        {
            Vector128<T> least = Vector128.Create(T.MaxValue);
            for (; i <= count - Vector128<T>.Count; i += Vector128<T>.Count)
            {
                Vector128<T> step = Vector128.LoadUnsafe(ref value, (nuint)(i + 1)) - Vector128.LoadUnsafe(ref value, (nuint)i);
                step.StoreUnsafe(ref delta, (nuint)i);
                least = Vector128.Min(least, step);
            }

            for (int lane = 0; lane < Vector128<T>.Count; lane++)
            {
                minimum = T.Min(minimum, least.GetElement(lane));
            }
        }

        for (; i < count; i++)
        {
            T step = unchecked(values[i + 1] - values[i]);
            deltas[i] = step;
            minimum = T.Min(minimum, step);
        }

        return minimum;
    }

    /// <summary>
    /// Takes <paramref name="minimum"/> from each of a block's <paramref name="count"/> deltas, and
    /// the bits each miniblock's widest then needs into <paramref name="widths"/>: an OR of its lanes,
    /// then a leading-zero count.
    /// </summary>
    private static void Widths(Span<uint> deltas, int count, uint minimum, Span<byte> widths) =>
        WidthsOf(deltas, count, minimum, widths);

    /// <inheritdoc cref="Widths(Span{uint}, int, uint, Span{byte})"/>
    private static void Widths(Span<ulong> deltas, int count, ulong minimum, Span<byte> widths) =>
        WidthsOf(deltas, count, minimum, widths);

    /// <summary><see cref="Widths(Span{uint}, int, uint, Span{byte})"/> of either width, in 256-bit vectors, or 128-bit ones where those are the widest.</summary>
    private static void WidthsOf<T>(Span<T> deltas, int count, T minimum, Span<byte> widths)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        ref T delta = ref MemoryMarshal.GetReference(deltas);
        int bitsOfT = Unsafe.SizeOf<T>() * 8;
        for (int m = 0; m < MiniblocksPerBlock; m++)
        {
            int i = m * MiniblockValues;
            int end = Math.Min(count, i + MiniblockValues);
            T bits = T.Zero;
            if (Vector256.IsHardwareAccelerated && end - i >= Vector256<T>.Count)
            {
                Vector256<T> least = Vector256.Create(minimum);
                Vector256<T> any = Vector256<T>.Zero;
                for (; i <= end - Vector256<T>.Count; i += Vector256<T>.Count)
                {
                    Vector256<T> less = Vector256.LoadUnsafe(ref delta, (nuint)i) - least;
                    less.StoreUnsafe(ref delta, (nuint)i);
                    any |= less;
                }

                for (int lane = 0; lane < Vector256<T>.Count; lane++)
                {
                    bits |= any.GetElement(lane);
                }
            }
            else if (Vector128.IsHardwareAccelerated && end - i >= Vector128<T>.Count)
            {
                Vector128<T> least = Vector128.Create(minimum);
                Vector128<T> any = Vector128<T>.Zero;
                for (; i <= end - Vector128<T>.Count; i += Vector128<T>.Count)
                {
                    Vector128<T> less = Vector128.LoadUnsafe(ref delta, (nuint)i) - least;
                    less.StoreUnsafe(ref delta, (nuint)i);
                    any |= less;
                }

                for (int lane = 0; lane < Vector128<T>.Count; lane++)
                {
                    bits |= any.GetElement(lane);
                }
            }

            for (; i < end; i++)
            {
                deltas[i] = unchecked(deltas[i] - minimum);
                bits |= deltas[i];
            }

            widths[m] = (byte)(bitsOfT - int.CreateTruncating(T.LeadingZeroCount(bits)));
        }
    }

    private static void RequireCount(Header header, int expected)
    {
        if (header.Count != expected)
        {
            ParquetThrow.Format($"A DELTA_BINARY_PACKED run declares {header.Count} values where its page holds {expected}.");
        }
    }

    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> data, ref int position, int count)
    {
        if (count > data.Length - position)
        {
            ParquetThrow.Truncated("DELTA_BINARY_PACKED block");
        }

        ReadOnlySpan<byte> taken = data.Slice(position, count);
        position += count;
        return taken;
    }

    /// <summary>Where an encoding goes: written into a span, or only counted, so that a price and a write walk the same blocks.</summary>
    private ref struct Output(Span<byte> destination, bool measure)
    {
        private readonly Span<byte> _destination = destination;
        private readonly bool _measure = measure;

        internal int Position { get; private set; }

        internal void Varint(ulong value)
        {
            Position += _measure
                ? Serialization.Varint.Size(value)
                : Serialization.Varint.Write(_destination[Position..], value);
        }

        internal void Bytes(scoped ReadOnlySpan<byte> bytes)
        {
            if (!_measure)
            {
                bytes.CopyTo(_destination[Position..]);
            }

            Position += bytes.Length;
        }

        internal void Pack32(scoped ReadOnlySpan<uint> values, int width)
        {
            int bytes = values.Length / 8 * width;
            if (!_measure)
            {
                BitPacking.Pack32(values, width, _destination[Position..]);
            }

            Position += bytes;
        }

        internal void Pack64(scoped ReadOnlySpan<ulong> values, int width)
        {
            int bytes = values.Length / 8 * width;
            if (!_measure)
            {
                BitPacking.Pack64(values, width, _destination[Position..]);
            }

            Position += bytes;
        }
    }

    /// <summary>The encoding's refusals of a varint.</summary>
    private readonly struct Errors : IVarintErrors
    {
        public static ulong Truncated(int position) => ParquetThrow.Format<ulong>("A DELTA_BINARY_PACKED varint runs past its page.");

        public static ulong Malformed(int position, byte value) => ParquetThrow.Format<ulong>("A DELTA_BINARY_PACKED varint holds more bits than its type.");
    }
}
