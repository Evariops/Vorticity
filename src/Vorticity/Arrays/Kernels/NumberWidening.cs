using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Vorticity.Arrays.Kernels;

/// <summary>
/// Numbers widened to a wider type, each as <c>CreateTruncating</c> makes it: integers of 8 to 32 bits to integers of
/// 64, signed by sign extension and unsigned by zeros, floats to doubles, exactly. On vectors of 256 bits, then 128, for
/// those; a loop a value for the rest of a span, and for every other pair (<see cref="WidenScalar{TFrom, TTo}"/>, the
/// twin the vectors are tested against).
/// </summary>
internal static class NumberWidening
{
    /// <summary>Each value of <paramref name="from"/> as a <typeparamref name="TTo"/>, into as many of <paramref name="into"/>.</summary>
    internal static void Widen<TFrom, TTo>(ReadOnlySpan<TFrom> from, Span<TTo> into)
        where TFrom : unmanaged, INumberBase<TFrom>
        where TTo : unmanaged, INumberBase<TTo>
    {
        Require(from.Length, into.Length);
        int count = into.Length;
        int done = 0;
        if (typeof(TTo) == typeof(long) || typeof(TTo) == typeof(ulong))
        {
            // A long and an ulong share their bits here: a value of 32 bits or fewer extends the same way into either.
            Span<long> wide = MemoryMarshal.Cast<TTo, long>(into);
            done = typeof(TFrom) == typeof(int) ? Signed(MemoryMarshal.Cast<TFrom, int>(from), wide)
                : typeof(TFrom) == typeof(uint) ? Unsigned(MemoryMarshal.Cast<TFrom, uint>(from), wide)
                : typeof(TFrom) == typeof(short) ? Signed(MemoryMarshal.Cast<TFrom, short>(from), wide)
                : typeof(TFrom) == typeof(ushort) ? Unsigned(MemoryMarshal.Cast<TFrom, ushort>(from), wide)
                : typeof(TFrom) == typeof(sbyte) ? Signed(MemoryMarshal.Cast<TFrom, sbyte>(from), wide)
                : typeof(TFrom) == typeof(byte) ? Unsigned(MemoryMarshal.Cast<TFrom, byte>(from), wide)
                : 0;
        }
        else if (typeof(TTo) == typeof(double) && typeof(TFrom) == typeof(float))
        {
            done = Floats(MemoryMarshal.Cast<TFrom, float>(from), MemoryMarshal.Cast<TTo, double>(into));
        }

        WidenScalar(from[done..count], into[done..]);
    }

    /// <summary>The loop a value of <see cref="Widen{TFrom, TTo}"/>.</summary>
    internal static void WidenScalar<TFrom, TTo>(ReadOnlySpan<TFrom> from, Span<TTo> into)
        where TFrom : unmanaged, INumberBase<TFrom>
        where TTo : unmanaged, INumberBase<TTo>
    {
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = TTo.CreateTruncating(from[i]);
        }
    }

    /// <summary>Signed 32-bit integers extended to 64 bits: how many, a whole number of vectors.</summary>
    private static int Signed(ReadOnlySpan<int> from, Span<long> into)
    {
        ref int source = ref MemoryMarshal.GetReference(from);
        ref long target = ref MemoryMarshal.GetReference(into);
        int count = into.Length;
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + Vector256<int>.Count <= count; i += Vector256<int>.Count)
            {
                (Vector256<long> low, Vector256<long> high) = Vector256.Widen(Vector256.LoadUnsafe(ref source, (nuint)i));
                low.StoreUnsafe(ref target, (nuint)i);
                high.StoreUnsafe(ref target, (nuint)(i + Vector256<long>.Count));
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            for (; i + Vector128<int>.Count <= count; i += Vector128<int>.Count)
            {
                (Vector128<long> low, Vector128<long> high) = Vector128.Widen(Vector128.LoadUnsafe(ref source, (nuint)i));
                low.StoreUnsafe(ref target, (nuint)i);
                high.StoreUnsafe(ref target, (nuint)(i + Vector128<long>.Count));
            }
        }

        return i;
    }

    /// <summary>Unsigned 32-bit integers extended by zeros to 64 bits: how many, a whole number of vectors.</summary>
    private static int Unsigned(ReadOnlySpan<uint> from, Span<long> into)
    {
        ref uint source = ref MemoryMarshal.GetReference(from);
        ref ulong target = ref Unsafe.As<long, ulong>(ref MemoryMarshal.GetReference(into));
        int count = into.Length;
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + Vector256<uint>.Count <= count; i += Vector256<uint>.Count)
            {
                (Vector256<ulong> low, Vector256<ulong> high) = Vector256.Widen(Vector256.LoadUnsafe(ref source, (nuint)i));
                low.StoreUnsafe(ref target, (nuint)i);
                high.StoreUnsafe(ref target, (nuint)(i + Vector256<ulong>.Count));
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            for (; i + Vector128<uint>.Count <= count; i += Vector128<uint>.Count)
            {
                (Vector128<ulong> low, Vector128<ulong> high) = Vector128.Widen(Vector128.LoadUnsafe(ref source, (nuint)i));
                low.StoreUnsafe(ref target, (nuint)i);
                high.StoreUnsafe(ref target, (nuint)(i + Vector128<ulong>.Count));
            }
        }

        return i;
    }

    /// <summary>Signed 16-bit integers extended to 64 bits, through 32: how many, a whole number of vectors.</summary>
    private static int Signed(ReadOnlySpan<short> from, Span<long> into)
    {
        ref short source = ref MemoryMarshal.GetReference(from);
        ref long target = ref MemoryMarshal.GetReference(into);
        int count = into.Length;
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + Vector256<short>.Count <= count; i += Vector256<short>.Count)
            {
                (Vector256<int> low, Vector256<int> high) = Vector256.Widen(Vector256.LoadUnsafe(ref source, (nuint)i));
                Store(low, ref target, i);
                Store(high, ref target, i + Vector256<int>.Count);
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            for (; i + Vector128<short>.Count <= count; i += Vector128<short>.Count)
            {
                (Vector128<int> low, Vector128<int> high) = Vector128.Widen(Vector128.LoadUnsafe(ref source, (nuint)i));
                Store(low, ref target, i);
                Store(high, ref target, i + Vector128<int>.Count);
            }
        }

        return i;
    }

    /// <summary>Unsigned 16-bit integers extended by zeros to 64 bits, through 32: how many, a whole number of vectors.</summary>
    private static int Unsigned(ReadOnlySpan<ushort> from, Span<long> into)
    {
        ref ushort source = ref MemoryMarshal.GetReference(from);
        ref ulong target = ref Unsafe.As<long, ulong>(ref MemoryMarshal.GetReference(into));
        int count = into.Length;
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + Vector256<ushort>.Count <= count; i += Vector256<ushort>.Count)
            {
                (Vector256<uint> low, Vector256<uint> high) = Vector256.Widen(Vector256.LoadUnsafe(ref source, (nuint)i));
                Store(low, ref target, i);
                Store(high, ref target, i + Vector256<uint>.Count);
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            for (; i + Vector128<ushort>.Count <= count; i += Vector128<ushort>.Count)
            {
                (Vector128<uint> low, Vector128<uint> high) = Vector128.Widen(Vector128.LoadUnsafe(ref source, (nuint)i));
                Store(low, ref target, i);
                Store(high, ref target, i + Vector128<uint>.Count);
            }
        }

        return i;
    }

    /// <summary>Signed bytes extended to 64 bits, through 16 and 32: how many, a whole number of vectors.</summary>
    private static int Signed(ReadOnlySpan<sbyte> from, Span<long> into)
    {
        ref sbyte source = ref MemoryMarshal.GetReference(from);
        ref long target = ref MemoryMarshal.GetReference(into);
        int count = into.Length;
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i + Vector128<sbyte>.Count <= count; i += Vector128<sbyte>.Count)
            {
                (Vector128<short> low, Vector128<short> high) = Vector128.Widen(Vector128.LoadUnsafe(ref source, (nuint)i));
                Store(low, ref target, i);
                Store(high, ref target, i + Vector128<short>.Count);
            }
        }

        return i;
    }

    /// <summary>Unsigned bytes extended by zeros to 64 bits, through 16 and 32: how many, a whole number of vectors.</summary>
    private static int Unsigned(ReadOnlySpan<byte> from, Span<long> into)
    {
        ref byte source = ref MemoryMarshal.GetReference(from);
        ref ulong target = ref Unsafe.As<long, ulong>(ref MemoryMarshal.GetReference(into));
        int count = into.Length;
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i + Vector128<byte>.Count <= count; i += Vector128<byte>.Count)
            {
                (Vector128<ushort> low, Vector128<ushort> high) = Vector128.Widen(Vector128.LoadUnsafe(ref source, (nuint)i));
                Store(low, ref target, i);
                Store(high, ref target, i + Vector128<ushort>.Count);
            }
        }

        return i;
    }

    /// <summary>Floats widened to doubles, exactly: how many, a whole number of vectors.</summary>
    private static int Floats(ReadOnlySpan<float> from, Span<double> into)
    {
        ref float source = ref MemoryMarshal.GetReference(from);
        ref double target = ref MemoryMarshal.GetReference(into);
        int count = into.Length;
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + Vector256<float>.Count <= count; i += Vector256<float>.Count)
            {
                (Vector256<double> low, Vector256<double> high) = Vector256.Widen(Vector256.LoadUnsafe(ref source, (nuint)i));
                low.StoreUnsafe(ref target, (nuint)i);
                high.StoreUnsafe(ref target, (nuint)(i + Vector256<double>.Count));
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            for (; i + Vector128<float>.Count <= count; i += Vector128<float>.Count)
            {
                (Vector128<double> low, Vector128<double> high) = Vector128.Widen(Vector128.LoadUnsafe(ref source, (nuint)i));
                low.StoreUnsafe(ref target, (nuint)i);
                high.StoreUnsafe(ref target, (nuint)(i + Vector128<double>.Count));
            }
        }

        return i;
    }

    /// <summary>
    /// Each 16 bytes of <paramref name="bytes"/> read as a big-endian 128-bit integer: the bytes of each turned end for end,
    /// two at a time on vectors of 256 bits, one on 128, a value at a time otherwise (<see cref="BigEndianScalar"/>).
    /// </summary>
    internal static void BigEndian(ReadOnlySpan<byte> bytes, Span<UInt128> into)
    {
        Require(bytes.Length, (long)into.Length * 16);
        int count = into.Length;
        int i = 0;
        if (BitConverter.IsLittleEndian)
        {
            ref byte source = ref MemoryMarshal.GetReference(bytes);
            ref byte target = ref Unsafe.As<UInt128, byte>(ref MemoryMarshal.GetReference(into));
            if (Vector256.IsHardwareAccelerated && count >= 2)
            {
                Vector256<byte> reverse = Vector256.Create(
                    (byte)15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17, 16);
                for (; i + 2 <= count; i += 2)
                {
                    Vector256.Shuffle(Vector256.LoadUnsafe(ref source, (nuint)(i * 16)), reverse).StoreUnsafe(ref target, (nuint)(i * 16));
                }
            }

            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<byte> reverse = Vector128.Create((byte)15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0);
                for (; i < count; i++)
                {
                    Vector128.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)(i * 16)), reverse).StoreUnsafe(ref target, (nuint)(i * 16));
                }
            }
        }

        BigEndianScalar(bytes[(i * 16)..], into[i..]);
    }

    /// <summary>The loop a value of <see cref="BigEndian"/>.</summary>
    internal static void BigEndianScalar(ReadOnlySpan<byte> bytes, Span<UInt128> into)
    {
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(bytes.Slice(i * 16, 16));
        }
    }

    /// <summary>
    /// Each long extended by its sign to 128 bits: the sign word made by a comparison with zero and laid after the value,
    /// four at a time on vectors of 256 bits, two on 128, a value at a time otherwise (<see cref="SignExtendScalar{T}"/>).
    /// </summary>
    internal static void SignExtend(ReadOnlySpan<long> from, Span<Int128> into)
    {
        Require(from.Length, into.Length);
        int count = into.Length;
        int i = 0;
        if (BitConverter.IsLittleEndian)
        {
            ref long source = ref MemoryMarshal.GetReference(from);
            ref long target = ref Unsafe.As<Int128, long>(ref MemoryMarshal.GetReference(into));
            if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
            {
                for (; i + 4 <= count; i += 4)
                {
                    Store(Vector256.LoadUnsafe(ref source, (nuint)i), ref target, 2 * i);
                }
            }

            for (; Vector128.IsHardwareAccelerated && i + 2 <= count; i += 2)
            {
                Store(Vector128.LoadUnsafe(ref source, (nuint)i), ref target, 2 * i);
            }
        }

        SignExtendScalar(from[i..count], into[i..]);
    }

    /// <summary>Each 32-bit integer extended by its sign to 128 bits, as <see cref="SignExtend(ReadOnlySpan{long}, Span{Int128})"/> does a long.</summary>
    internal static void SignExtend(ReadOnlySpan<int> from, Span<Int128> into)
    {
        Require(from.Length, into.Length);
        int count = into.Length;
        int i = 0;
        if (BitConverter.IsLittleEndian)
        {
            ref int source = ref MemoryMarshal.GetReference(from);
            ref long target = ref Unsafe.As<Int128, long>(ref MemoryMarshal.GetReference(into));
            if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
            {
                for (; i + 4 <= count; i += 4)
                {
                    Store(System.Runtime.Intrinsics.X86.Avx2.ConvertToVector256Int64(Vector128.LoadUnsafe(ref source, (nuint)i)), ref target, 2 * i);
                }
            }

            for (; Vector128.IsHardwareAccelerated && i + 2 <= count; i += 2)
            {
                Store(Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<long>(ref Unsafe.As<int, byte>(ref Unsafe.Add(ref source, i)))).AsInt32()), ref target, 2 * i);
            }
        }

        SignExtendScalar(from[i..count], into[i..]);
    }

    /// <summary>
    /// Throws unless the source holds what the destination's values are made from: checked once a call, since the vectors
    /// read the source without a bound.
    /// </summary>
    private static void Require(long have, long need)
    {
        if (have < need)
        {
            throw new ArgumentException($"The source holds {have} of the {need} values or bytes the destination is made from.");
        }
    }

    /// <summary>The loop a value of the sign extensions to 128 bits.</summary>
    internal static void SignExtendScalar<T>(ReadOnlySpan<T> from, Span<Int128> into)
        where T : unmanaged, IBinaryInteger<T>
    {
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = Int128.CreateTruncating(from[i]);
        }
    }

    /// <summary>Four longs laid at <paramref name="at"/> as four 128-bit integers, each its value then its sign word.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector256<long> values, ref long target, int at)
    {
        Vector256<long> signs = System.Runtime.Intrinsics.X86.Avx2.CompareGreaterThan(Vector256<long>.Zero, values);
        Vector256<long> low = System.Runtime.Intrinsics.X86.Avx2.UnpackLow(values, signs);
        Vector256<long> high = System.Runtime.Intrinsics.X86.Avx2.UnpackHigh(values, signs);
        System.Runtime.Intrinsics.X86.Avx2.Permute2x128(low, high, 0x20).StoreUnsafe(ref target, (nuint)at);
        System.Runtime.Intrinsics.X86.Avx2.Permute2x128(low, high, 0x31).StoreUnsafe(ref target, (nuint)(at + 4));
    }

    /// <summary>Two longs laid at <paramref name="at"/> as two 128-bit integers, each its value then its sign word.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<long> values, ref long target, int at)
    {
        Vector128<long> signs = Vector128.LessThan(values, Vector128<long>.Zero);
        if (System.Runtime.Intrinsics.X86.Sse2.IsSupported)
        {
            System.Runtime.Intrinsics.X86.Sse2.UnpackLow(values, signs).StoreUnsafe(ref target, (nuint)at);
            System.Runtime.Intrinsics.X86.Sse2.UnpackHigh(values, signs).StoreUnsafe(ref target, (nuint)(at + 2));
        }
        else if (System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported)
        {
            System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.ZipLow(values, signs).StoreUnsafe(ref target, (nuint)at);
            System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.ZipHigh(values, signs).StoreUnsafe(ref target, (nuint)(at + 2));
        }
        else
        {
            Vector128.Create(values.GetElement(0), signs.GetElement(0)).StoreUnsafe(ref target, (nuint)at);
            Vector128.Create(values.GetElement(1), signs.GetElement(1)).StoreUnsafe(ref target, (nuint)(at + 2));
        }
    }

    /// <summary>Eight signed 32-bit lanes extended into eight longs at <paramref name="at"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector256<int> lanes, ref long target, int at)
    {
        (Vector256<long> low, Vector256<long> high) = Vector256.Widen(lanes);
        low.StoreUnsafe(ref target, (nuint)at);
        high.StoreUnsafe(ref target, (nuint)(at + Vector256<long>.Count));
    }

    /// <summary>Eight unsigned 32-bit lanes extended into eight words at <paramref name="at"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector256<uint> lanes, ref ulong target, int at)
    {
        (Vector256<ulong> low, Vector256<ulong> high) = Vector256.Widen(lanes);
        low.StoreUnsafe(ref target, (nuint)at);
        high.StoreUnsafe(ref target, (nuint)(at + Vector256<ulong>.Count));
    }

    /// <summary>Four signed 32-bit lanes extended into four longs at <paramref name="at"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<int> lanes, ref long target, int at)
    {
        (Vector128<long> low, Vector128<long> high) = Vector128.Widen(lanes);
        low.StoreUnsafe(ref target, (nuint)at);
        high.StoreUnsafe(ref target, (nuint)(at + Vector128<long>.Count));
    }

    /// <summary>Four unsigned 32-bit lanes extended into four words at <paramref name="at"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<uint> lanes, ref ulong target, int at)
    {
        (Vector128<ulong> low, Vector128<ulong> high) = Vector128.Widen(lanes);
        low.StoreUnsafe(ref target, (nuint)at);
        high.StoreUnsafe(ref target, (nuint)(at + Vector128<ulong>.Count));
    }

    /// <summary>Eight signed 16-bit lanes extended into eight longs at <paramref name="at"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<short> lanes, ref long target, int at)
    {
        (Vector128<int> low, Vector128<int> high) = Vector128.Widen(lanes);
        Store(low, ref target, at);
        Store(high, ref target, at + Vector128<int>.Count);
    }

    /// <summary>Eight unsigned 16-bit lanes extended into eight words at <paramref name="at"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<ushort> lanes, ref ulong target, int at)
    {
        (Vector128<uint> low, Vector128<uint> high) = Vector128.Widen(lanes);
        Store(low, ref target, at);
        Store(high, ref target, at + Vector128<uint>.Count);
    }
}
