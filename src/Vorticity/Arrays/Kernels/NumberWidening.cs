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
