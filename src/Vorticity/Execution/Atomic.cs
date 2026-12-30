using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Vorticity.Execution;

/// <summary>
/// The reads and changes of a value of 64 bits that several threads share: <see cref="Interlocked"/>'s and
/// <see cref="Volatile"/>'s in a 64-bit process, and in a 32-bit one the same for as long as the value lies within a line of
/// the cache.
/// </summary>
/// <remarks>
/// <para>
/// A 32-bit process reads such a value by a locked instruction, as it changes it, and its collector places an object at any
/// multiple of four bytes: one value in sixteen lies across two lines, and the instruction then stops every core's access to
/// memory. On an Intel Xeon 8573C each took 105 µs, 300 to 545 µs with four threads at it, where one within a line takes
/// 10 ns; an AMD EPYC takes 1 µs (measured 2026-12-30). One such count of the process's memory budget had its questions take
/// three times as long.
/// </para>
/// <para>
/// Such a value is read and written in its two halves under a gate instead. It is pinned while it is, so that every thread at
/// it meanwhile finds it at one address, and goes the same way.
/// </para>
/// <para>
/// <c>BannedSymbols.txt</c> refuses the runtime's own for these types: this file alone calls them.
/// </para>
/// </remarks>
internal static unsafe class Atomic
{
    /// <summary>The bytes of a line of the cache of every x86 processor.</summary>
    private const int Line = 64;

    /// <summary>The gates the values across two lines share, by their address: each on a line of its own.</summary>
    private const int Gates = 64;

    private static readonly int[] s_gates = new int[Gates * (Line / sizeof(int))];

    /// <summary>Whether each of these is one plain or locked instruction wherever the value lies.</summary>
    private static bool Wide
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => IntPtr.Size == sizeof(long);
    }

    /// <summary>The value, read whole: what is read after it is read later.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long Read(ref readonly long value)
    {
        if (Wide)
        {
            return Volatile.Read(in value);
        }

        fixed (long* at = &value)
        {
            return Straddles(at) ? ReadApart(at) : Interlocked.Read(ref *at);
        }
    }

    /// <inheritdoc cref="Read(ref readonly long)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Read(ref readonly ulong value) => (ulong)Read(ref Unsafe.As<ulong, long>(ref Unsafe.AsRef(in value)));

    /// <inheritdoc cref="Read(ref readonly long)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double Read(ref readonly double value) => BitConverter.Int64BitsToDouble(Read(ref Unsafe.As<double, long>(ref Unsafe.AsRef(in value))));

    /// <summary><paramref name="written"/> written whole: what was written before it was written earlier.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Write(ref long value, long written)
    {
        if (Wide)
        {
            Volatile.Write(ref value, written);
            return;
        }

        _ = Exchange(ref value, written);
    }

    /// <inheritdoc cref="Write(ref long, long)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Write(ref ulong value, ulong written) => Write(ref Unsafe.As<ulong, long>(ref value), (long)written);

    /// <inheritdoc cref="Write(ref long, long)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Write(ref double value, double written) => Write(ref Unsafe.As<double, long>(ref value), BitConverter.DoubleToInt64Bits(written));

    /// <summary><paramref name="more"/> added.</summary>
    /// <returns>The sum.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long Add(ref long value, long more)
    {
        if (Wide)
        {
            return Interlocked.Add(ref value, more);
        }

        fixed (long* at = &value)
        {
            return Straddles(at) ? AddApart(at, more) : Interlocked.Add(ref *at, more);
        }
    }

    /// <inheritdoc cref="Add(ref long, long)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Add(ref ulong value, ulong more) => (ulong)Add(ref Unsafe.As<ulong, long>(ref value), (long)more);

    /// <summary>One added.</summary>
    /// <returns>The sum.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long Increment(ref long value) => Add(ref value, 1);

    /// <summary>One taken away.</summary>
    /// <returns>What is left.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long Decrement(ref long value) => Add(ref value, -1);

    /// <summary><paramref name="written"/> written in the place of the value.</summary>
    /// <returns>The value before.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long Exchange(ref long value, long written)
    {
        if (Wide)
        {
            return Interlocked.Exchange(ref value, written);
        }

        fixed (long* at = &value)
        {
            return Straddles(at) ? ExchangeApart(at, written) : Interlocked.Exchange(ref *at, written);
        }
    }

    /// <inheritdoc cref="Exchange(ref long, long)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Exchange(ref ulong value, ulong written) => (ulong)Exchange(ref Unsafe.As<ulong, long>(ref value), (long)written);

    /// <inheritdoc cref="Exchange(ref long, long)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double Exchange(ref double value, double written) =>
        BitConverter.Int64BitsToDouble(Exchange(ref Unsafe.As<double, long>(ref value), BitConverter.DoubleToInt64Bits(written)));

    /// <summary><paramref name="written"/> written in the place of the value where it is <paramref name="expected"/>.</summary>
    /// <returns>The value before, written over or not.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long CompareExchange(ref long value, long written, long expected)
    {
        if (Wide)
        {
            return Interlocked.CompareExchange(ref value, written, expected);
        }

        fixed (long* at = &value)
        {
            return Straddles(at) ? CompareExchangeApart(at, written, expected) : Interlocked.CompareExchange(ref *at, written, expected);
        }
    }

    /// <inheritdoc cref="CompareExchange(ref long, long, long)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong CompareExchange(ref ulong value, ulong written, ulong expected) =>
        (ulong)CompareExchange(ref Unsafe.As<ulong, long>(ref value), (long)written, (long)expected);

    /// <inheritdoc cref="CompareExchange(ref long, long, long)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double CompareExchange(ref double value, double written, double expected) =>
        BitConverter.Int64BitsToDouble(
            CompareExchange(ref Unsafe.As<double, long>(ref value), BitConverter.DoubleToInt64Bits(written), BitConverter.DoubleToInt64Bits(expected)));

    /// <summary>Whether the eight bytes at <paramref name="at"/> lie across two lines.</summary>
    internal static bool Straddles(long* at) => ((nuint)at & (Line - 1)) > Line - sizeof(long);

    /// <summary><see cref="Read(ref readonly long)"/> of a value across two lines, pinned.</summary>
    internal static long ReadApart(long* at)
    {
        ref int gate = ref Enter(at);
        long value = *at;
        Exit(ref gate);
        return value;
    }

    /// <summary><see cref="Add(ref long, long)"/> to a value across two lines, pinned.</summary>
    internal static long AddApart(long* at, long more)
    {
        ref int gate = ref Enter(at);
        long sum = *at + more;
        *at = sum;
        Exit(ref gate);
        return sum;
    }

    /// <summary><see cref="Exchange(ref long, long)"/> of a value across two lines, pinned.</summary>
    internal static long ExchangeApart(long* at, long written)
    {
        ref int gate = ref Enter(at);
        long before = *at;
        *at = written;
        Exit(ref gate);
        return before;
    }

    /// <summary><see cref="CompareExchange(ref long, long, long)"/> of a value across two lines, pinned.</summary>
    internal static long CompareExchangeApart(long* at, long written, long expected)
    {
        ref int gate = ref Enter(at);
        long before = *at;
        if (before == expected)
        {
            *at = written;
        }

        Exit(ref gate);
        return before;
    }

    /// <summary>The gate of the value at <paramref name="at"/>, taken: for a few instructions, so that a thread that finds it taken spins.</summary>
    private static ref int Enter(long* at)
    {
        ref int gate = ref s_gates[(int)((nuint)at / Line % Gates) * (Line / sizeof(int))];
        SpinWait wait = default;
        while (Interlocked.CompareExchange(ref gate, 1, 0) != 0)
        {
            // Never a sleep: a millisecond is fifteen on Windows.
            wait.SpinOnce(sleep1Threshold: -1);
        }

        return ref gate;
    }

    /// <summary>The gate given back, as fully ordered as the locked instruction it stands for.</summary>
    private static void Exit(ref int gate) => _ = Interlocked.Exchange(ref gate, 0);
}
