using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Vorticity.Parquet.Encodings;

/// <summary>
/// BYTE_STREAM_SPLIT, read and written: <c>K</c> streams of <c>N</c> bytes for <c>N</c> values of
/// <c>K</c> bytes, the <c>k</c>-th byte of every value in the <c>k</c>-th stream, the streams back
/// to back.
/// </summary>
/// <remarks>
/// It changes no size: what it buys is a codec's ratio on floating point, whose exponent bytes
/// repeat where its mantissa's do not. Values of two, four and eight bytes go sixteen at a time where
/// SSE2 or AdvSimd have the shuffles, thirty-two where AVX2 has them, a transpose of 16-byte blocks:
/// gathered by byte interleaves, split by pulling even bytes from odd ones. Any other width goes by
/// tiles of sixteen values by sixteen streams, transposed in four rounds of interleaves; what is left,
/// a stream at a time.
/// </remarks>
internal static class ByteStreamSplit
{
    /// <summary>Gathers the streams of <paramref name="source"/> back into values of <paramref name="width"/> bytes.</summary>
    /// <exception cref="ParquetFormatException">The bytes are not a whole number of values.</exception>
    internal static void Decode(ReadOnlySpan<byte> source, int width, Span<byte> destination)
    {
        if (width <= 0 || source.Length % width != 0 || destination.Length < source.Length)
        {
            ParquetThrow.Format($"A BYTE_STREAM_SPLIT page of {source.Length} bytes is not a whole number of values of {width} bytes.");
        }

        int count = source.Length / width;
        int done = width switch
        {
            1 => Copy(source, destination),
            2 => Interleave2(source, destination, count),
            4 => Interleave4(source, destination, count),
            8 => Interleave8(source, destination, count),
            _ => InterleaveAny(source, width, destination, count),
        };

        GatherFrom(done, source, width, destination, count);
    }

    /// <summary>Splits values of <paramref name="width"/> bytes into their streams.</summary>
    internal static void Encode(ReadOnlySpan<byte> values, int width, Span<byte> destination)
    {
        int count = values.Length / width;
        if (destination.Length < count * width)
        {
            throw new ArgumentException("The destination holds fewer bytes than the values.", nameof(destination));
        }

        int done = width switch
        {
            1 => Copy(values, destination),
            2 => Split2(values, destination, count),
            4 => Split4(values, destination, count),
            8 => Split8(values, destination, count),
            _ => SplitAny(values, width, destination, count),
        };

        SplitFrom(done, values, width, destination, count);
    }

    /// <summary>Values of one byte are their own stream; the values done.</summary>
    private static int Copy(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        source.CopyTo(destination);
        return source.Length;
    }

    /// <summary>
    /// Values <paramref name="from"/> on gathered from the streams a stream at a time: each stream read in order, its bytes
    /// written a value apart, the reads never <paramref name="width"/> streams at once, which a page of a round number of
    /// values would place a multiple of 4 KiB apart, in one set of the L1.
    /// </summary>
    private static void GatherFrom(int from, ReadOnlySpan<byte> source, int width, Span<byte> destination, int count)
    {
        ref byte streams = ref MemoryMarshal.GetReference(source);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        for (int k = 0; k < width; k++)
        {
            ref byte stream = ref Unsafe.Add(ref streams, (nint)k * count);
            for (int i = from; i < count; i++)
            {
                Unsafe.Add(ref into, ((nint)i * width) + k) = Unsafe.Add(ref stream, i);
            }
        }
    }

    /// <summary>
    /// Values <paramref name="from"/> on split into the streams: up to eight bytes a value at a time, the values read in
    /// order and each stream written in order; wider, a stream at a time, so that no more than one stream is written at
    /// once, where a value's many would fall in one set of the L1.
    /// </summary>
    private static void SplitFrom(int from, ReadOnlySpan<byte> values, int width, Span<byte> destination, int count)
    {
        ref byte source = ref MemoryMarshal.GetReference(values);
        ref byte streams = ref MemoryMarshal.GetReference(destination);
        if (width > 8)
        {
            for (int k = 0; k < width; k++)
            {
                ref byte stream = ref Unsafe.Add(ref streams, (nint)k * count);
                for (int i = from; i < count; i++)
                {
                    Unsafe.Add(ref stream, i) = Unsafe.Add(ref source, ((nint)i * width) + k);
                }
            }

            return;
        }

        for (int i = from; i < count; i++)
        {
            ref byte value = ref Unsafe.Add(ref source, (nint)i * width);
            for (int k = 0; k < width; k++)
            {
                Unsafe.Add(ref streams, ((nint)k * count) + i) = Unsafe.Add(ref value, k);
            }
        }
    }

    /// <summary>
    /// Streams into values of any width, sixteen streams by sixteen values a tile, the tile's bytes transposed: a value's
    /// row is stored whole, sixteen bytes, at its place, which writes past the value where it holds fewer, into the next
    /// value's, stored after it. The streams are taken by sixteen from the last group, which may hold fewer, so that what it
    /// writes past falls in the first group's bytes of the next value, stored last. The tiles stop where a row would
    /// write past the destination; the values done.
    /// </summary>
    private static int InterleaveAny(ReadOnlySpan<byte> source, int width, Span<byte> destination, int count)
    {
        int groups = (width + 15) >> 4;
        int last = width - ((groups - 1) << 4);
        long reach = (16L * groups) - width;
        ref byte from = ref MemoryMarshal.GetReference(source);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int i = 0;
        if (Avx2.IsSupported)
        {
            for (; i + 32 <= count && ((long)(i + 32) * width) + reach <= destination.Length; i += 32)
            {
                for (int g = groups - 1; g >= 0; g--)
                {
                    nuint top = (nuint)((g == groups - 1 ? last : 16) - 1);
                    GatherTile(ref from, ref into, (nuint)(((long)(g << 4) * count) + i), (nuint)count, top, (nuint)(((long)i * width) + (g << 4)), (nuint)width);
                }
            }

            return i;
        }

        if (!Sse2.IsSupported && !AdvSimd.Arm64.IsSupported)
        {
            return 0;
        }

        for (; i + 16 <= count && ((long)(i + 16) * width) + reach <= destination.Length; i += 16)
        {
            for (int g = groups - 1; g >= 0; g--)
            {
                nuint top = (nuint)((g == groups - 1 ? last : 16) - 1);
                GatherTile128(ref from, ref into, (nuint)(((long)(g << 4) * count) + i), (nuint)count, top, (nuint)(((long)i * width) + (g << 4)), (nuint)width);
            }
        }

        return i;
    }

    /// <summary>
    /// Values of any width into their streams, sixteen values by sixteen streams a tile: each value's row read sixteen
    /// bytes at a time, past the value where it holds fewer, the tile transposed, each stream's bytes stored whole. The
    /// tiles stop where a row would read past the values; the values done.
    /// </summary>
    private static int SplitAny(ReadOnlySpan<byte> values, int width, Span<byte> destination, int count)
    {
        int groups = (width + 15) >> 4;
        int last = width - ((groups - 1) << 4);
        long reach = (16L * groups) - width;
        ref byte from = ref MemoryMarshal.GetReference(values);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int i = 0;
        if (Avx2.IsSupported)
        {
            for (; i + 32 <= count && ((long)(i + 32) * width) + reach <= values.Length; i += 32)
            {
                for (int g = 0; g < groups; g++)
                {
                    nuint top = (nuint)((g == groups - 1 ? last : 16) - 1);
                    SplitTile(ref from, ref into, (nuint)(((long)i * width) + (g << 4)), (nuint)width, top, (nuint)(((long)(g << 4) * count) + i), (nuint)count);
                }
            }

            return i;
        }

        if (!Sse2.IsSupported && !AdvSimd.Arm64.IsSupported)
        {
            return 0;
        }

        for (; i + 16 <= count && ((long)(i + 16) * width) + reach <= values.Length; i += 16)
        {
            for (int g = 0; g < groups; g++)
            {
                nuint top = (nuint)((g == groups - 1 ? last : 16) - 1);
                SplitTile128(ref from, ref into, (nuint)(((long)i * width) + (g << 4)), (nuint)width, top, (nuint)(((long)(g << 4) * count) + i), (nuint)count);
            }
        }

        return i;
    }

    /// <summary>
    /// Two tiles of sixteen streams by sixteen values gathered, side by side in the lanes: stream <c>k</c> of the tile read at
    /// <paramref name="stream"/> plus <c>k</c> strides of <paramref name="count"/> bytes, the streams past <paramref name="top"/>
    /// read again as the last, whose bytes fall past each value and are written over; then transposed, and each value's
    /// row stored at <paramref name="at"/> plus <c>v</c> strides of <paramref name="width"/>, the high lane's sixteen values on.
    /// </summary>
    /// <remarks>
    /// The transpose: four rounds that zip row <c>j</c> with row <c>j + 8</c> into rows <c>2j</c> and <c>2j + 1</c>, each round
    /// moving a bit of the column into the row and one of the row into the column, which four rounds exchange.
    /// </remarks>
    private static void GatherTile(ref byte from, ref byte into, nuint stream, nuint count, nuint top, nuint at, nuint width)
    {
        Vector256<byte> x0 = Vector256.LoadUnsafe(ref from, stream);
        Vector256<byte> x1 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(1, top) * count));
        Vector256<byte> x2 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(2, top) * count));
        Vector256<byte> x3 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(3, top) * count));
        Vector256<byte> x4 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(4, top) * count));
        Vector256<byte> x5 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(5, top) * count));
        Vector256<byte> x6 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(6, top) * count));
        Vector256<byte> x7 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(7, top) * count));
        Vector256<byte> x8 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(8, top) * count));
        Vector256<byte> x9 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(9, top) * count));
        Vector256<byte> x10 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(10, top) * count));
        Vector256<byte> x11 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(11, top) * count));
        Vector256<byte> x12 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(12, top) * count));
        Vector256<byte> x13 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(13, top) * count));
        Vector256<byte> x14 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(14, top) * count));
        Vector256<byte> x15 = Vector256.LoadUnsafe(ref from, stream + (Math.Min(15, top) * count));
        for (int round = 0; round < 4; round++)
        {
            Vector256<byte> y0 = Avx2.UnpackLow(x0, x8), y1 = Avx2.UnpackHigh(x0, x8);
            Vector256<byte> y2 = Avx2.UnpackLow(x1, x9), y3 = Avx2.UnpackHigh(x1, x9);
            Vector256<byte> y4 = Avx2.UnpackLow(x2, x10), y5 = Avx2.UnpackHigh(x2, x10);
            Vector256<byte> y6 = Avx2.UnpackLow(x3, x11), y7 = Avx2.UnpackHigh(x3, x11);
            Vector256<byte> y8 = Avx2.UnpackLow(x4, x12), y9 = Avx2.UnpackHigh(x4, x12);
            Vector256<byte> y10 = Avx2.UnpackLow(x5, x13), y11 = Avx2.UnpackHigh(x5, x13);
            Vector256<byte> y12 = Avx2.UnpackLow(x6, x14), y13 = Avx2.UnpackHigh(x6, x14);
            Vector256<byte> y14 = Avx2.UnpackLow(x7, x15), y15 = Avx2.UnpackHigh(x7, x15);
            (x0, x1, x2, x3, x4, x5, x6, x7) = (y0, y1, y2, y3, y4, y5, y6, y7);
            (x8, x9, x10, x11, x12, x13, x14, x15) = (y8, y9, y10, y11, y12, y13, y14, y15);
        }

        x0.GetLower().StoreUnsafe(ref into, at);
        x1.GetLower().StoreUnsafe(ref into, at + width);
        x2.GetLower().StoreUnsafe(ref into, at + (2 * width));
        x3.GetLower().StoreUnsafe(ref into, at + (3 * width));
        x4.GetLower().StoreUnsafe(ref into, at + (4 * width));
        x5.GetLower().StoreUnsafe(ref into, at + (5 * width));
        x6.GetLower().StoreUnsafe(ref into, at + (6 * width));
        x7.GetLower().StoreUnsafe(ref into, at + (7 * width));
        x8.GetLower().StoreUnsafe(ref into, at + (8 * width));
        x9.GetLower().StoreUnsafe(ref into, at + (9 * width));
        x10.GetLower().StoreUnsafe(ref into, at + (10 * width));
        x11.GetLower().StoreUnsafe(ref into, at + (11 * width));
        x12.GetLower().StoreUnsafe(ref into, at + (12 * width));
        x13.GetLower().StoreUnsafe(ref into, at + (13 * width));
        x14.GetLower().StoreUnsafe(ref into, at + (14 * width));
        x15.GetLower().StoreUnsafe(ref into, at + (15 * width));
        at += 16 * width;
        x0.GetUpper().StoreUnsafe(ref into, at);
        x1.GetUpper().StoreUnsafe(ref into, at + width);
        x2.GetUpper().StoreUnsafe(ref into, at + (2 * width));
        x3.GetUpper().StoreUnsafe(ref into, at + (3 * width));
        x4.GetUpper().StoreUnsafe(ref into, at + (4 * width));
        x5.GetUpper().StoreUnsafe(ref into, at + (5 * width));
        x6.GetUpper().StoreUnsafe(ref into, at + (6 * width));
        x7.GetUpper().StoreUnsafe(ref into, at + (7 * width));
        x8.GetUpper().StoreUnsafe(ref into, at + (8 * width));
        x9.GetUpper().StoreUnsafe(ref into, at + (9 * width));
        x10.GetUpper().StoreUnsafe(ref into, at + (10 * width));
        x11.GetUpper().StoreUnsafe(ref into, at + (11 * width));
        x12.GetUpper().StoreUnsafe(ref into, at + (12 * width));
        x13.GetUpper().StoreUnsafe(ref into, at + (13 * width));
        x14.GetUpper().StoreUnsafe(ref into, at + (14 * width));
        x15.GetUpper().StoreUnsafe(ref into, at + (15 * width));
    }

    /// <summary>
    /// Two tiles of sixteen values by sixteen streams split, side by side in the lanes: value <c>v</c>'s sixteen bytes read
    /// at <paramref name="at"/> plus <c>v</c> strides of <paramref name="width"/>, the high lane's sixteen values on; then
    /// transposed as <see cref="GatherTile"/> does, and the streams to <paramref name="top"/> stored at
    /// <paramref name="stream"/> plus <c>k</c> strides of <paramref name="count"/>.
    /// </summary>
    private static void SplitTile(ref byte from, ref byte into, nuint at, nuint width, nuint top, nuint stream, nuint count)
    {
        nuint half = 16 * width;
        Vector256<byte> x0 = Lanes(ref from, at, half);
        Vector256<byte> x1 = Lanes(ref from, at + width, half);
        Vector256<byte> x2 = Lanes(ref from, at + (2 * width), half);
        Vector256<byte> x3 = Lanes(ref from, at + (3 * width), half);
        Vector256<byte> x4 = Lanes(ref from, at + (4 * width), half);
        Vector256<byte> x5 = Lanes(ref from, at + (5 * width), half);
        Vector256<byte> x6 = Lanes(ref from, at + (6 * width), half);
        Vector256<byte> x7 = Lanes(ref from, at + (7 * width), half);
        Vector256<byte> x8 = Lanes(ref from, at + (8 * width), half);
        Vector256<byte> x9 = Lanes(ref from, at + (9 * width), half);
        Vector256<byte> x10 = Lanes(ref from, at + (10 * width), half);
        Vector256<byte> x11 = Lanes(ref from, at + (11 * width), half);
        Vector256<byte> x12 = Lanes(ref from, at + (12 * width), half);
        Vector256<byte> x13 = Lanes(ref from, at + (13 * width), half);
        Vector256<byte> x14 = Lanes(ref from, at + (14 * width), half);
        Vector256<byte> x15 = Lanes(ref from, at + (15 * width), half);
        for (int round = 0; round < 4; round++)
        {
            Vector256<byte> y0 = Avx2.UnpackLow(x0, x8), y1 = Avx2.UnpackHigh(x0, x8);
            Vector256<byte> y2 = Avx2.UnpackLow(x1, x9), y3 = Avx2.UnpackHigh(x1, x9);
            Vector256<byte> y4 = Avx2.UnpackLow(x2, x10), y5 = Avx2.UnpackHigh(x2, x10);
            Vector256<byte> y6 = Avx2.UnpackLow(x3, x11), y7 = Avx2.UnpackHigh(x3, x11);
            Vector256<byte> y8 = Avx2.UnpackLow(x4, x12), y9 = Avx2.UnpackHigh(x4, x12);
            Vector256<byte> y10 = Avx2.UnpackLow(x5, x13), y11 = Avx2.UnpackHigh(x5, x13);
            Vector256<byte> y12 = Avx2.UnpackLow(x6, x14), y13 = Avx2.UnpackHigh(x6, x14);
            Vector256<byte> y14 = Avx2.UnpackLow(x7, x15), y15 = Avx2.UnpackHigh(x7, x15);
            (x0, x1, x2, x3, x4, x5, x6, x7) = (y0, y1, y2, y3, y4, y5, y6, y7);
            (x8, x9, x10, x11, x12, x13, x14, x15) = (y8, y9, y10, y11, y12, y13, y14, y15);
        }

        // From the last stream down, a stream past the tile's stored over by those before it.
        x15.StoreUnsafe(ref into, stream + (Math.Min(15, top) * count));
        x14.StoreUnsafe(ref into, stream + (Math.Min(14, top) * count));
        x13.StoreUnsafe(ref into, stream + (Math.Min(13, top) * count));
        x12.StoreUnsafe(ref into, stream + (Math.Min(12, top) * count));
        x11.StoreUnsafe(ref into, stream + (Math.Min(11, top) * count));
        x10.StoreUnsafe(ref into, stream + (Math.Min(10, top) * count));
        x9.StoreUnsafe(ref into, stream + (Math.Min(9, top) * count));
        x8.StoreUnsafe(ref into, stream + (Math.Min(8, top) * count));
        x7.StoreUnsafe(ref into, stream + (Math.Min(7, top) * count));
        x6.StoreUnsafe(ref into, stream + (Math.Min(6, top) * count));
        x5.StoreUnsafe(ref into, stream + (Math.Min(5, top) * count));
        x4.StoreUnsafe(ref into, stream + (Math.Min(4, top) * count));
        x3.StoreUnsafe(ref into, stream + (Math.Min(3, top) * count));
        x2.StoreUnsafe(ref into, stream + (Math.Min(2, top) * count));
        x1.StoreUnsafe(ref into, stream + (Math.Min(1, top) * count));
        x0.StoreUnsafe(ref into, stream);
    }

    /// <summary>
    /// One tile of sixteen streams by sixteen values gathered, as <see cref="GatherTile"/> gathers each lane's.
    /// </summary>
    private static void GatherTile128(ref byte from, ref byte into, nuint stream, nuint count, nuint top, nuint at, nuint width)
    {
        Vector128<byte> x0 = Vector128.LoadUnsafe(ref from, stream);
        Vector128<byte> x1 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(1, top) * count));
        Vector128<byte> x2 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(2, top) * count));
        Vector128<byte> x3 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(3, top) * count));
        Vector128<byte> x4 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(4, top) * count));
        Vector128<byte> x5 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(5, top) * count));
        Vector128<byte> x6 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(6, top) * count));
        Vector128<byte> x7 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(7, top) * count));
        Vector128<byte> x8 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(8, top) * count));
        Vector128<byte> x9 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(9, top) * count));
        Vector128<byte> x10 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(10, top) * count));
        Vector128<byte> x11 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(11, top) * count));
        Vector128<byte> x12 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(12, top) * count));
        Vector128<byte> x13 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(13, top) * count));
        Vector128<byte> x14 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(14, top) * count));
        Vector128<byte> x15 = Vector128.LoadUnsafe(ref from, stream + (Math.Min(15, top) * count));
        for (int round = 0; round < 4; round++)
        {
            Vector128<byte> y0 = ZipLow(x0, x8), y1 = ZipHigh(x0, x8);
            Vector128<byte> y2 = ZipLow(x1, x9), y3 = ZipHigh(x1, x9);
            Vector128<byte> y4 = ZipLow(x2, x10), y5 = ZipHigh(x2, x10);
            Vector128<byte> y6 = ZipLow(x3, x11), y7 = ZipHigh(x3, x11);
            Vector128<byte> y8 = ZipLow(x4, x12), y9 = ZipHigh(x4, x12);
            Vector128<byte> y10 = ZipLow(x5, x13), y11 = ZipHigh(x5, x13);
            Vector128<byte> y12 = ZipLow(x6, x14), y13 = ZipHigh(x6, x14);
            Vector128<byte> y14 = ZipLow(x7, x15), y15 = ZipHigh(x7, x15);
            (x0, x1, x2, x3, x4, x5, x6, x7) = (y0, y1, y2, y3, y4, y5, y6, y7);
            (x8, x9, x10, x11, x12, x13, x14, x15) = (y8, y9, y10, y11, y12, y13, y14, y15);
        }

        x0.StoreUnsafe(ref into, at);
        x1.StoreUnsafe(ref into, at + width);
        x2.StoreUnsafe(ref into, at + (2 * width));
        x3.StoreUnsafe(ref into, at + (3 * width));
        x4.StoreUnsafe(ref into, at + (4 * width));
        x5.StoreUnsafe(ref into, at + (5 * width));
        x6.StoreUnsafe(ref into, at + (6 * width));
        x7.StoreUnsafe(ref into, at + (7 * width));
        x8.StoreUnsafe(ref into, at + (8 * width));
        x9.StoreUnsafe(ref into, at + (9 * width));
        x10.StoreUnsafe(ref into, at + (10 * width));
        x11.StoreUnsafe(ref into, at + (11 * width));
        x12.StoreUnsafe(ref into, at + (12 * width));
        x13.StoreUnsafe(ref into, at + (13 * width));
        x14.StoreUnsafe(ref into, at + (14 * width));
        x15.StoreUnsafe(ref into, at + (15 * width));
    }

    /// <summary>One tile of sixteen values by sixteen streams split, as <see cref="SplitTile"/> splits each lane's.</summary>
    private static void SplitTile128(ref byte from, ref byte into, nuint at, nuint width, nuint top, nuint stream, nuint count)
    {
        Vector128<byte> x0 = Vector128.LoadUnsafe(ref from, at);
        Vector128<byte> x1 = Vector128.LoadUnsafe(ref from, at + width);
        Vector128<byte> x2 = Vector128.LoadUnsafe(ref from, at + (2 * width));
        Vector128<byte> x3 = Vector128.LoadUnsafe(ref from, at + (3 * width));
        Vector128<byte> x4 = Vector128.LoadUnsafe(ref from, at + (4 * width));
        Vector128<byte> x5 = Vector128.LoadUnsafe(ref from, at + (5 * width));
        Vector128<byte> x6 = Vector128.LoadUnsafe(ref from, at + (6 * width));
        Vector128<byte> x7 = Vector128.LoadUnsafe(ref from, at + (7 * width));
        Vector128<byte> x8 = Vector128.LoadUnsafe(ref from, at + (8 * width));
        Vector128<byte> x9 = Vector128.LoadUnsafe(ref from, at + (9 * width));
        Vector128<byte> x10 = Vector128.LoadUnsafe(ref from, at + (10 * width));
        Vector128<byte> x11 = Vector128.LoadUnsafe(ref from, at + (11 * width));
        Vector128<byte> x12 = Vector128.LoadUnsafe(ref from, at + (12 * width));
        Vector128<byte> x13 = Vector128.LoadUnsafe(ref from, at + (13 * width));
        Vector128<byte> x14 = Vector128.LoadUnsafe(ref from, at + (14 * width));
        Vector128<byte> x15 = Vector128.LoadUnsafe(ref from, at + (15 * width));
        for (int round = 0; round < 4; round++)
        {
            Vector128<byte> y0 = ZipLow(x0, x8), y1 = ZipHigh(x0, x8);
            Vector128<byte> y2 = ZipLow(x1, x9), y3 = ZipHigh(x1, x9);
            Vector128<byte> y4 = ZipLow(x2, x10), y5 = ZipHigh(x2, x10);
            Vector128<byte> y6 = ZipLow(x3, x11), y7 = ZipHigh(x3, x11);
            Vector128<byte> y8 = ZipLow(x4, x12), y9 = ZipHigh(x4, x12);
            Vector128<byte> y10 = ZipLow(x5, x13), y11 = ZipHigh(x5, x13);
            Vector128<byte> y12 = ZipLow(x6, x14), y13 = ZipHigh(x6, x14);
            Vector128<byte> y14 = ZipLow(x7, x15), y15 = ZipHigh(x7, x15);
            (x0, x1, x2, x3, x4, x5, x6, x7) = (y0, y1, y2, y3, y4, y5, y6, y7);
            (x8, x9, x10, x11, x12, x13, x14, x15) = (y8, y9, y10, y11, y12, y13, y14, y15);
        }

        x15.StoreUnsafe(ref into, stream + (Math.Min(15, top) * count));
        x14.StoreUnsafe(ref into, stream + (Math.Min(14, top) * count));
        x13.StoreUnsafe(ref into, stream + (Math.Min(13, top) * count));
        x12.StoreUnsafe(ref into, stream + (Math.Min(12, top) * count));
        x11.StoreUnsafe(ref into, stream + (Math.Min(11, top) * count));
        x10.StoreUnsafe(ref into, stream + (Math.Min(10, top) * count));
        x9.StoreUnsafe(ref into, stream + (Math.Min(9, top) * count));
        x8.StoreUnsafe(ref into, stream + (Math.Min(8, top) * count));
        x7.StoreUnsafe(ref into, stream + (Math.Min(7, top) * count));
        x6.StoreUnsafe(ref into, stream + (Math.Min(6, top) * count));
        x5.StoreUnsafe(ref into, stream + (Math.Min(5, top) * count));
        x4.StoreUnsafe(ref into, stream + (Math.Min(4, top) * count));
        x3.StoreUnsafe(ref into, stream + (Math.Min(3, top) * count));
        x2.StoreUnsafe(ref into, stream + (Math.Min(2, top) * count));
        x1.StoreUnsafe(ref into, stream + (Math.Min(1, top) * count));
        x0.StoreUnsafe(ref into, stream);
    }

    /// <summary>Values of two bytes into two streams, sixteen values a step; the values done.</summary>
    private static int Split2(ReadOnlySpan<byte> values, Span<byte> destination, int count)
    {
        if (!Sse2.IsSupported && !AdvSimd.Arm64.IsSupported)
        {
            return 0;
        }

        ref byte from = ref MemoryMarshal.GetReference(values);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int i = 0;
        if (Avx2.IsSupported)
        {
            // Sixteen values a lane, as below: each lane's streams are the next sixteen bytes of the low lane's.
            for (; i + 32 <= count; i += 32)
            {
                nuint at = (nuint)(i * 2);
                Vector256<byte> v0 = Lanes(ref from, at, 32);
                Vector256<byte> v1 = Lanes(ref from, at + 16, 32);
                Even(v0, v1).StoreUnsafe(ref into, (nuint)i);
                Odd(v0, v1).StoreUnsafe(ref into, (nuint)(count + i));
            }
        }

        for (; i + 16 <= count; i += 16)
        {
            nuint at = (nuint)(i * 2);
            Vector128<byte> v0 = Vector128.LoadUnsafe(ref from, at);
            Vector128<byte> v1 = Vector128.LoadUnsafe(ref from, at + 16);
            Even(v0, v1).StoreUnsafe(ref into, (nuint)i);
            Odd(v0, v1).StoreUnsafe(ref into, (nuint)(count + i));
        }

        return i;
    }

    /// <summary>
    /// Values of four bytes into four streams, sixteen values a step: the even and odd bytes of each
    /// pair of vectors pulled apart, twice; the values done.
    /// </summary>
    private static int Split4(ReadOnlySpan<byte> values, Span<byte> destination, int count)
    {
        if (!Sse2.IsSupported && !AdvSimd.Arm64.IsSupported)
        {
            return 0;
        }

        ref byte from = ref MemoryMarshal.GetReference(values);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int i = 0;
        if (Avx2.IsSupported)
        {
            for (; i + 32 <= count; i += 32)
            {
                nuint at = (nuint)(i * 4);
                Vector256<byte> v0 = Lanes(ref from, at, 64);
                Vector256<byte> v1 = Lanes(ref from, at + 16, 64);
                Vector256<byte> v2 = Lanes(ref from, at + 32, 64);
                Vector256<byte> v3 = Lanes(ref from, at + 48, 64);
                Vector256<byte> even0 = Even(v0, v1);
                Vector256<byte> odd0 = Odd(v0, v1);
                Vector256<byte> even1 = Even(v2, v3);
                Vector256<byte> odd1 = Odd(v2, v3);
                Even(even0, even1).StoreUnsafe(ref into, (nuint)i);
                Even(odd0, odd1).StoreUnsafe(ref into, (nuint)(count + i));
                Odd(even0, even1).StoreUnsafe(ref into, (nuint)((2 * count) + i));
                Odd(odd0, odd1).StoreUnsafe(ref into, (nuint)((3 * count) + i));
            }
        }

        for (; i + 16 <= count; i += 16)
        {
            nuint at = (nuint)(i * 4);
            Vector128<byte> v0 = Vector128.LoadUnsafe(ref from, at);
            Vector128<byte> v1 = Vector128.LoadUnsafe(ref from, at + 16);
            Vector128<byte> v2 = Vector128.LoadUnsafe(ref from, at + 32);
            Vector128<byte> v3 = Vector128.LoadUnsafe(ref from, at + 48);

            // Bytes 0 and 2, then 1 and 3, of values 0 to 7 and 8 to 15; then each pair apart.
            Vector128<byte> even0 = Even(v0, v1);
            Vector128<byte> odd0 = Odd(v0, v1);
            Vector128<byte> even1 = Even(v2, v3);
            Vector128<byte> odd1 = Odd(v2, v3);
            Even(even0, even1).StoreUnsafe(ref into, (nuint)i);
            Even(odd0, odd1).StoreUnsafe(ref into, (nuint)(count + i));
            Odd(even0, even1).StoreUnsafe(ref into, (nuint)((2 * count) + i));
            Odd(odd0, odd1).StoreUnsafe(ref into, (nuint)((3 * count) + i));
        }

        return i;
    }

    /// <summary>
    /// Values of eight bytes into eight streams, sixteen values a step: the even and odd bytes pulled
    /// apart three times; the values done.
    /// </summary>
    private static int Split8(ReadOnlySpan<byte> values, Span<byte> destination, int count)
    {
        if (!Sse2.IsSupported && !AdvSimd.Arm64.IsSupported)
        {
            return 0;
        }

        ref byte from = ref MemoryMarshal.GetReference(values);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int i = 0;
        if (Avx2.IsSupported)
        {
            for (; i + 32 <= count; i += 32)
            {
                nuint at = (nuint)(i * 8);
                Vector256<byte> v0 = Lanes(ref from, at, 128);
                Vector256<byte> v1 = Lanes(ref from, at + 16, 128);
                Vector256<byte> v2 = Lanes(ref from, at + 32, 128);
                Vector256<byte> v3 = Lanes(ref from, at + 48, 128);
                Vector256<byte> v4 = Lanes(ref from, at + 64, 128);
                Vector256<byte> v5 = Lanes(ref from, at + 80, 128);
                Vector256<byte> v6 = Lanes(ref from, at + 96, 128);
                Vector256<byte> v7 = Lanes(ref from, at + 112, 128);
                Vector256<byte> e0 = Even(v0, v1);
                Vector256<byte> o0 = Odd(v0, v1);
                Vector256<byte> e1 = Even(v2, v3);
                Vector256<byte> o1 = Odd(v2, v3);
                Vector256<byte> e2 = Even(v4, v5);
                Vector256<byte> o2 = Odd(v4, v5);
                Vector256<byte> e3 = Even(v6, v7);
                Vector256<byte> o3 = Odd(v6, v7);
                Vector256<byte> b04a = Even(e0, e1);
                Vector256<byte> b26a = Odd(e0, e1);
                Vector256<byte> b04b = Even(e2, e3);
                Vector256<byte> b26b = Odd(e2, e3);
                Vector256<byte> b15a = Even(o0, o1);
                Vector256<byte> b37a = Odd(o0, o1);
                Vector256<byte> b15b = Even(o2, o3);
                Vector256<byte> b37b = Odd(o2, o3);
                Even(b04a, b04b).StoreUnsafe(ref into, (nuint)i);
                Even(b15a, b15b).StoreUnsafe(ref into, (nuint)(count + i));
                Even(b26a, b26b).StoreUnsafe(ref into, (nuint)((2 * count) + i));
                Even(b37a, b37b).StoreUnsafe(ref into, (nuint)((3 * count) + i));
                Odd(b04a, b04b).StoreUnsafe(ref into, (nuint)((4 * count) + i));
                Odd(b15a, b15b).StoreUnsafe(ref into, (nuint)((5 * count) + i));
                Odd(b26a, b26b).StoreUnsafe(ref into, (nuint)((6 * count) + i));
                Odd(b37a, b37b).StoreUnsafe(ref into, (nuint)((7 * count) + i));
            }
        }

        for (; i + 16 <= count; i += 16)
        {
            nuint at = (nuint)(i * 8);
            Vector128<byte> v0 = Vector128.LoadUnsafe(ref from, at);
            Vector128<byte> v1 = Vector128.LoadUnsafe(ref from, at + 16);
            Vector128<byte> v2 = Vector128.LoadUnsafe(ref from, at + 32);
            Vector128<byte> v3 = Vector128.LoadUnsafe(ref from, at + 48);
            Vector128<byte> v4 = Vector128.LoadUnsafe(ref from, at + 64);
            Vector128<byte> v5 = Vector128.LoadUnsafe(ref from, at + 80);
            Vector128<byte> v6 = Vector128.LoadUnsafe(ref from, at + 96);
            Vector128<byte> v7 = Vector128.LoadUnsafe(ref from, at + 112);

            // Bytes 0, 2, 4 and 6, and 1, 3, 5 and 7, of four values each.
            Vector128<byte> e0 = Even(v0, v1);
            Vector128<byte> o0 = Odd(v0, v1);
            Vector128<byte> e1 = Even(v2, v3);
            Vector128<byte> o1 = Odd(v2, v3);
            Vector128<byte> e2 = Even(v4, v5);
            Vector128<byte> o2 = Odd(v4, v5);
            Vector128<byte> e3 = Even(v6, v7);
            Vector128<byte> o3 = Odd(v6, v7);

            // Bytes 0 and 4, 2 and 6, 1 and 5, 3 and 7, of eight values each.
            Vector128<byte> b04a = Even(e0, e1);
            Vector128<byte> b26a = Odd(e0, e1);
            Vector128<byte> b04b = Even(e2, e3);
            Vector128<byte> b26b = Odd(e2, e3);
            Vector128<byte> b15a = Even(o0, o1);
            Vector128<byte> b37a = Odd(o0, o1);
            Vector128<byte> b15b = Even(o2, o3);
            Vector128<byte> b37b = Odd(o2, o3);

            Even(b04a, b04b).StoreUnsafe(ref into, (nuint)i);
            Even(b15a, b15b).StoreUnsafe(ref into, (nuint)(count + i));
            Even(b26a, b26b).StoreUnsafe(ref into, (nuint)((2 * count) + i));
            Even(b37a, b37b).StoreUnsafe(ref into, (nuint)((3 * count) + i));
            Odd(b04a, b04b).StoreUnsafe(ref into, (nuint)((4 * count) + i));
            Odd(b15a, b15b).StoreUnsafe(ref into, (nuint)((5 * count) + i));
            Odd(b26a, b26b).StoreUnsafe(ref into, (nuint)((6 * count) + i));
            Odd(b37a, b37b).StoreUnsafe(ref into, (nuint)((7 * count) + i));
        }

        return i;
    }

    /// <summary>Two streams into values of two bytes, sixteen values a step; the values done.</summary>
    private static int Interleave2(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        if (!Sse2.IsSupported && !AdvSimd.Arm64.IsSupported)
        {
            return 0;
        }

        ref byte from = ref MemoryMarshal.GetReference(source);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int i = 0;
        if (Avx2.IsSupported)
        {
            // Each lane zips its sixteen values, the low lanes' and the high lanes' then stored together.
            for (; i + 32 <= count; i += 32)
            {
                Vector256<byte> s0 = Vector256.LoadUnsafe(ref from, (nuint)i);
                Vector256<byte> s1 = Vector256.LoadUnsafe(ref from, (nuint)(count + i));
                Vector256<byte> o0 = Avx2.UnpackLow(s0, s1);
                Vector256<byte> o1 = Avx2.UnpackHigh(s0, s1);
                nuint at = (nuint)(i * 2);
                Avx2.Permute2x128(o0, o1, 0x20).StoreUnsafe(ref into, at);
                Avx2.Permute2x128(o0, o1, 0x31).StoreUnsafe(ref into, at + 32);
            }
        }

        for (; i + 16 <= count; i += 16)
        {
            Vector128<byte> s0 = Vector128.LoadUnsafe(ref from, (nuint)i);
            Vector128<byte> s1 = Vector128.LoadUnsafe(ref from, (nuint)(count + i));
            nuint at = (nuint)(i * 2);
            ZipLow(s0, s1).StoreUnsafe(ref into, at);
            ZipHigh(s0, s1).StoreUnsafe(ref into, at + 16);
        }

        return i;
    }

    /// <summary>Four streams into values of four bytes, sixteen values a step; the values done.</summary>
    private static int Interleave4(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        if (!Sse2.IsSupported && !AdvSimd.Arm64.IsSupported)
        {
            return 0;
        }

        ref byte from = ref MemoryMarshal.GetReference(source);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int i = 0;
        if (Avx2.IsSupported)
        {
            // Each lane gathers its sixteen values as below, the lanes' quarters then paired across them.
            for (; i + 32 <= count; i += 32)
            {
                Vector256<byte> s0 = Vector256.LoadUnsafe(ref from, (nuint)i);
                Vector256<byte> s1 = Vector256.LoadUnsafe(ref from, (nuint)(count + i));
                Vector256<byte> s2 = Vector256.LoadUnsafe(ref from, (nuint)((2 * count) + i));
                Vector256<byte> s3 = Vector256.LoadUnsafe(ref from, (nuint)((3 * count) + i));
                Vector256<ushort> low01 = Avx2.UnpackLow(s0, s1).AsUInt16();
                Vector256<ushort> high01 = Avx2.UnpackHigh(s0, s1).AsUInt16();
                Vector256<ushort> low23 = Avx2.UnpackLow(s2, s3).AsUInt16();
                Vector256<ushort> high23 = Avx2.UnpackHigh(s2, s3).AsUInt16();
                Vector256<byte> o0 = Avx2.UnpackLow(low01, low23).AsByte();
                Vector256<byte> o1 = Avx2.UnpackHigh(low01, low23).AsByte();
                Vector256<byte> o2 = Avx2.UnpackLow(high01, high23).AsByte();
                Vector256<byte> o3 = Avx2.UnpackHigh(high01, high23).AsByte();
                nuint at = (nuint)(i * 4);
                Avx2.Permute2x128(o0, o1, 0x20).StoreUnsafe(ref into, at);
                Avx2.Permute2x128(o2, o3, 0x20).StoreUnsafe(ref into, at + 32);
                Avx2.Permute2x128(o0, o1, 0x31).StoreUnsafe(ref into, at + 64);
                Avx2.Permute2x128(o2, o3, 0x31).StoreUnsafe(ref into, at + 96);
            }
        }

        for (; i + 16 <= count; i += 16)
        {
            Vector128<byte> s0 = Vector128.LoadUnsafe(ref from, (nuint)i);
            Vector128<byte> s1 = Vector128.LoadUnsafe(ref from, (nuint)(count + i));
            Vector128<byte> s2 = Vector128.LoadUnsafe(ref from, (nuint)((2 * count) + i));
            Vector128<byte> s3 = Vector128.LoadUnsafe(ref from, (nuint)((3 * count) + i));

            // Bytes 0 and 1 of each value side by side, then 2 and 3, then the two pairs together.
            Vector128<byte> low01 = ZipLow(s0, s1);
            Vector128<byte> high01 = ZipHigh(s0, s1);
            Vector128<byte> low23 = ZipLow(s2, s3);
            Vector128<byte> high23 = ZipHigh(s2, s3);
            nuint at = (nuint)(i * 4);
            ZipLow(low01.AsUInt16(), low23.AsUInt16()).AsByte().StoreUnsafe(ref into, at);
            ZipHigh(low01.AsUInt16(), low23.AsUInt16()).AsByte().StoreUnsafe(ref into, at + 16);
            ZipLow(high01.AsUInt16(), high23.AsUInt16()).AsByte().StoreUnsafe(ref into, at + 32);
            ZipHigh(high01.AsUInt16(), high23.AsUInt16()).AsByte().StoreUnsafe(ref into, at + 48);
        }

        return i;
    }

    /// <summary>Eight streams into values of eight bytes, sixteen values a step; the values done.</summary>
    private static int Interleave8(ReadOnlySpan<byte> source, Span<byte> destination, int count)
    {
        if (!Sse2.IsSupported && !AdvSimd.Arm64.IsSupported)
        {
            return 0;
        }

        ref byte from = ref MemoryMarshal.GetReference(source);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int i = 0;
        if (Avx2.IsSupported)
        {
            // Each lane gathers its sixteen values as below, the lanes' quarters then paired across them.
            for (; i + 32 <= count; i += 32)
            {
                Vector256<byte> s0 = Vector256.LoadUnsafe(ref from, (nuint)i);
                Vector256<byte> s1 = Vector256.LoadUnsafe(ref from, (nuint)(count + i));
                Vector256<byte> s2 = Vector256.LoadUnsafe(ref from, (nuint)((2 * count) + i));
                Vector256<byte> s3 = Vector256.LoadUnsafe(ref from, (nuint)((3 * count) + i));
                Vector256<byte> s4 = Vector256.LoadUnsafe(ref from, (nuint)((4 * count) + i));
                Vector256<byte> s5 = Vector256.LoadUnsafe(ref from, (nuint)((5 * count) + i));
                Vector256<byte> s6 = Vector256.LoadUnsafe(ref from, (nuint)((6 * count) + i));
                Vector256<byte> s7 = Vector256.LoadUnsafe(ref from, (nuint)((7 * count) + i));
                Vector256<ushort> a0 = Avx2.UnpackLow(s0, s1).AsUInt16();
                Vector256<ushort> a1 = Avx2.UnpackHigh(s0, s1).AsUInt16();
                Vector256<ushort> b0 = Avx2.UnpackLow(s2, s3).AsUInt16();
                Vector256<ushort> b1 = Avx2.UnpackHigh(s2, s3).AsUInt16();
                Vector256<ushort> c0 = Avx2.UnpackLow(s4, s5).AsUInt16();
                Vector256<ushort> c1 = Avx2.UnpackHigh(s4, s5).AsUInt16();
                Vector256<ushort> d0 = Avx2.UnpackLow(s6, s7).AsUInt16();
                Vector256<ushort> d1 = Avx2.UnpackHigh(s6, s7).AsUInt16();
                Vector256<uint> ab0 = Avx2.UnpackLow(a0, b0).AsUInt32();
                Vector256<uint> ab1 = Avx2.UnpackHigh(a0, b0).AsUInt32();
                Vector256<uint> ab2 = Avx2.UnpackLow(a1, b1).AsUInt32();
                Vector256<uint> ab3 = Avx2.UnpackHigh(a1, b1).AsUInt32();
                Vector256<uint> cd0 = Avx2.UnpackLow(c0, d0).AsUInt32();
                Vector256<uint> cd1 = Avx2.UnpackHigh(c0, d0).AsUInt32();
                Vector256<uint> cd2 = Avx2.UnpackLow(c1, d1).AsUInt32();
                Vector256<uint> cd3 = Avx2.UnpackHigh(c1, d1).AsUInt32();
                Vector256<byte> o0 = Avx2.UnpackLow(ab0, cd0).AsByte();
                Vector256<byte> o1 = Avx2.UnpackHigh(ab0, cd0).AsByte();
                Vector256<byte> o2 = Avx2.UnpackLow(ab1, cd1).AsByte();
                Vector256<byte> o3 = Avx2.UnpackHigh(ab1, cd1).AsByte();
                Vector256<byte> o4 = Avx2.UnpackLow(ab2, cd2).AsByte();
                Vector256<byte> o5 = Avx2.UnpackHigh(ab2, cd2).AsByte();
                Vector256<byte> o6 = Avx2.UnpackLow(ab3, cd3).AsByte();
                Vector256<byte> o7 = Avx2.UnpackHigh(ab3, cd3).AsByte();
                nuint at = (nuint)(i * 8);
                Avx2.Permute2x128(o0, o1, 0x20).StoreUnsafe(ref into, at);
                Avx2.Permute2x128(o2, o3, 0x20).StoreUnsafe(ref into, at + 32);
                Avx2.Permute2x128(o4, o5, 0x20).StoreUnsafe(ref into, at + 64);
                Avx2.Permute2x128(o6, o7, 0x20).StoreUnsafe(ref into, at + 96);
                Avx2.Permute2x128(o0, o1, 0x31).StoreUnsafe(ref into, at + 128);
                Avx2.Permute2x128(o2, o3, 0x31).StoreUnsafe(ref into, at + 160);
                Avx2.Permute2x128(o4, o5, 0x31).StoreUnsafe(ref into, at + 192);
                Avx2.Permute2x128(o6, o7, 0x31).StoreUnsafe(ref into, at + 224);
            }
        }

        for (; i + 16 <= count; i += 16)
        {
            Vector128<byte> s0 = Vector128.LoadUnsafe(ref from, (nuint)i);
            Vector128<byte> s1 = Vector128.LoadUnsafe(ref from, (nuint)(count + i));
            Vector128<byte> s2 = Vector128.LoadUnsafe(ref from, (nuint)((2 * count) + i));
            Vector128<byte> s3 = Vector128.LoadUnsafe(ref from, (nuint)((3 * count) + i));
            Vector128<byte> s4 = Vector128.LoadUnsafe(ref from, (nuint)((4 * count) + i));
            Vector128<byte> s5 = Vector128.LoadUnsafe(ref from, (nuint)((5 * count) + i));
            Vector128<byte> s6 = Vector128.LoadUnsafe(ref from, (nuint)((6 * count) + i));
            Vector128<byte> s7 = Vector128.LoadUnsafe(ref from, (nuint)((7 * count) + i));

            // Pairs of bytes, quartets of bytes, then the eight bytes of each value.
            Vector128<ushort> a0 = ZipLow(s0, s1).AsUInt16();
            Vector128<ushort> a1 = ZipHigh(s0, s1).AsUInt16();
            Vector128<ushort> b0 = ZipLow(s2, s3).AsUInt16();
            Vector128<ushort> b1 = ZipHigh(s2, s3).AsUInt16();
            Vector128<ushort> c0 = ZipLow(s4, s5).AsUInt16();
            Vector128<ushort> c1 = ZipHigh(s4, s5).AsUInt16();
            Vector128<ushort> d0 = ZipLow(s6, s7).AsUInt16();
            Vector128<ushort> d1 = ZipHigh(s6, s7).AsUInt16();
            Vector128<uint> ab0 = ZipLow(a0, b0).AsUInt32();
            Vector128<uint> ab1 = ZipHigh(a0, b0).AsUInt32();
            Vector128<uint> ab2 = ZipLow(a1, b1).AsUInt32();
            Vector128<uint> ab3 = ZipHigh(a1, b1).AsUInt32();
            Vector128<uint> cd0 = ZipLow(c0, d0).AsUInt32();
            Vector128<uint> cd1 = ZipHigh(c0, d0).AsUInt32();
            Vector128<uint> cd2 = ZipLow(c1, d1).AsUInt32();
            Vector128<uint> cd3 = ZipHigh(c1, d1).AsUInt32();
            nuint at = (nuint)(i * 8);
            ZipLow(ab0, cd0).AsByte().StoreUnsafe(ref into, at);
            ZipHigh(ab0, cd0).AsByte().StoreUnsafe(ref into, at + 16);
            ZipLow(ab1, cd1).AsByte().StoreUnsafe(ref into, at + 32);
            ZipHigh(ab1, cd1).AsByte().StoreUnsafe(ref into, at + 48);
            ZipLow(ab2, cd2).AsByte().StoreUnsafe(ref into, at + 64);
            ZipHigh(ab2, cd2).AsByte().StoreUnsafe(ref into, at + 80);
            ZipLow(ab3, cd3).AsByte().StoreUnsafe(ref into, at + 96);
            ZipHigh(ab3, cd3).AsByte().StoreUnsafe(ref into, at + 112);
        }

        return i;
    }

    /// <summary>The sixteen bytes at <paramref name="at"/> in the low lane, those <paramref name="half"/> bytes on in the high one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Lanes(ref byte from, nuint at, nuint half) =>
        Vector256.Create(Vector128.LoadUnsafe(ref from, at), Vector128.LoadUnsafe(ref from, at + half));

    /// <summary>In each lane, the even bytes of <paramref name="left"/>'s, then those of <paramref name="right"/>'s.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Even(Vector256<byte> left, Vector256<byte> right)
    {
        Vector256<ushort> low = Vector256.Create((ushort)0x00FF);
        return Avx2.PackUnsignedSaturate((left.AsUInt16() & low).AsInt16(), (right.AsUInt16() & low).AsInt16());
    }

    /// <summary>In each lane, the odd bytes of <paramref name="left"/>'s, then those of <paramref name="right"/>'s.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Odd(Vector256<byte> left, Vector256<byte> right) =>
        Avx2.PackUnsignedSaturate(Avx2.ShiftRightLogical(left.AsUInt16(), 8).AsInt16(), Avx2.ShiftRightLogical(right.AsUInt16(), 8).AsInt16());

    /// <summary>The even bytes of <paramref name="left"/>, then those of <paramref name="right"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Even(Vector128<byte> left, Vector128<byte> right)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.UnzipEven(left, right);
        }

        Vector128<ushort> low = Vector128.Create((ushort)0x00FF);
        return Sse2.PackUnsignedSaturate((left.AsUInt16() & low).AsInt16(), (right.AsUInt16() & low).AsInt16());
    }

    /// <summary>The odd bytes of <paramref name="left"/>, then those of <paramref name="right"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Odd(Vector128<byte> left, Vector128<byte> right)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.UnzipOdd(left, right);
        }

        return Sse2.PackUnsignedSaturate(
            Sse2.ShiftRightLogical(left.AsUInt16(), 8).AsInt16(),
            Sse2.ShiftRightLogical(right.AsUInt16(), 8).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ZipLow(Vector128<byte> left, Vector128<byte> right) =>
        Sse2.IsSupported ? Sse2.UnpackLow(left, right) : AdvSimd.Arm64.ZipLow(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ZipHigh(Vector128<byte> left, Vector128<byte> right) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(left, right) : AdvSimd.Arm64.ZipHigh(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> ZipLow(Vector128<ushort> left, Vector128<ushort> right) =>
        Sse2.IsSupported ? Sse2.UnpackLow(left, right) : AdvSimd.Arm64.ZipLow(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> ZipHigh(Vector128<ushort> left, Vector128<ushort> right) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(left, right) : AdvSimd.Arm64.ZipHigh(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> ZipLow(Vector128<uint> left, Vector128<uint> right) =>
        Sse2.IsSupported ? Sse2.UnpackLow(left, right) : AdvSimd.Arm64.ZipLow(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> ZipHigh(Vector128<uint> left, Vector128<uint> right) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(left, right) : AdvSimd.Arm64.ZipHigh(left, right);
}
