using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Vorticity.Arrays.Decoders.Compressed;

internal static partial class FastLanes
{
    /// <summary>Whether <see cref="Lines512{T, TSink}"/> runs here; both terms are constants of the machine code.</summary>
    private static bool Wide512 => Vector512.IsHardwareAccelerated && Avx512BW.IsSupported;

    /// <summary>Whether <see cref="Lines256{T, TSink}"/> runs here.</summary>
    private static bool Wide256 => Vector256.IsHardwareAccelerated && Avx2.IsSupported;

    /// <summary>
    /// What becomes of a row of a block, 128 bytes of values the kernel holds in registers: two vectors of 512 bits or
    /// four of 256, in row order.
    /// </summary>
    /// <remarks>
    /// The kernel is one, whatever is asked of the values: writing them out, writing them with a reference added, or
    /// writing a bit for each that a range holds. The sink is a type, so each question is compiled into a kernel of its
    /// own, and its two constants are locals of the kernel, which stay in registers over the whole run.
    /// </remarks>
    private interface IRowSink<T>
        where T : unmanaged
    {
        /// <summary>The bytes a block of 1 024 values writes.</summary>
        static abstract nuint BlockBytes { get; }

        /// <summary>Writes a row whose first value is <paramref name="row"/> bytes of values into its block.</summary>
        static abstract void Write(
            ref byte block, nuint row, Vector512<T> v0, Vector512<T> v1, Vector512<T> first, Vector512<T> second);

        /// <summary><inheritdoc cref="Write(ref byte, nuint, Vector512{T}, Vector512{T}, Vector512{T}, Vector512{T})"/></summary>
        static abstract void Write(
            ref byte block, nuint row, Vector256<T> v0, Vector256<T> v1, Vector256<T> v2, Vector256<T> v3,
            Vector256<T> first, Vector256<T> second);
    }

    /// <summary>The values themselves.</summary>
    private readonly struct Stored<T> : IRowSink<T>
        where T : unmanaged
    {
        public static nuint BlockBytes => (nuint)(BlockSize * Unsafe.SizeOf<T>());

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(
            ref byte block, nuint row, Vector512<T> v0, Vector512<T> v1, Vector512<T> first, Vector512<T> second)
        {
            ref byte into = ref Unsafe.AddByteOffset(ref block, row);
            v0.AsByte().StoreUnsafe(ref into);
            v1.AsByte().StoreUnsafe(ref into, 64);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(
            ref byte block, nuint row, Vector256<T> v0, Vector256<T> v1, Vector256<T> v2, Vector256<T> v3,
            Vector256<T> first, Vector256<T> second)
        {
            ref byte into = ref Unsafe.AddByteOffset(ref block, row);
            v0.AsByte().StoreUnsafe(ref into);
            v1.AsByte().StoreUnsafe(ref into, 32);
            v2.AsByte().StoreUnsafe(ref into, 64);
            v3.AsByte().StoreUnsafe(ref into, 96);
        }
    }

    /// <summary>The values with the first constant added to each, wrapping.</summary>
    private readonly struct StoredAdding<T> : IRowSink<T>
        where T : unmanaged
    {
        public static nuint BlockBytes => Stored<T>.BlockBytes;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(
            ref byte block, nuint row, Vector512<T> v0, Vector512<T> v1, Vector512<T> first, Vector512<T> second) =>
            Stored<T>.Write(ref block, row, v0 + first, v1 + first, first, second);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(
            ref byte block, nuint row, Vector256<T> v0, Vector256<T> v1, Vector256<T> v2, Vector256<T> v3,
            Vector256<T> first, Vector256<T> second) =>
            Stored<T>.Write(ref block, row, v0 + first, v1 + first, v2 + first, v3 + first, first, second);
    }

    /// <summary>
    /// A bit for each value <c>v</c> with <c>v - first &lt;= second</c>, wrapping. A row's values are consecutive rows of the
    /// block and their count a multiple of 8, so the row owns the bytes its bits fall in and writes them whole.
    /// </summary>
    private readonly struct Judged<T> : IRowSink<T>
        where T : unmanaged
    {
        public static nuint BlockBytes => BlockSize / 8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(
            ref byte block, nuint row, Vector512<T> v0, Vector512<T> v1, Vector512<T> first, Vector512<T> second)
        {
            ref byte into = ref Unsafe.AddByteOffset(ref block, row / (nuint)(Unsafe.SizeOf<T>() * 8));
            ulong low = Vector512.LessThanOrEqual(v0 - first, second).ExtractMostSignificantBits();
            ulong high = Vector512.LessThanOrEqual(v1 - first, second).ExtractMostSignificantBits();
            if (Unsafe.SizeOf<T>() == 1)
            {
                Unsafe.WriteUnaligned(ref into, low);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref into, 8), high);
            }
            else if (Unsafe.SizeOf<T>() == 2)
            {
                Unsafe.WriteUnaligned(ref into, (uint)low);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref into, 4), (uint)high);
            }
            else if (Unsafe.SizeOf<T>() == 4)
            {
                Unsafe.WriteUnaligned(ref into, (ushort)low);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref into, 2), (ushort)high);
            }
            else
            {
                into = (byte)low;
                Unsafe.AddByteOffset(ref into, 1) = (byte)high;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(
            ref byte block, nuint row, Vector256<T> v0, Vector256<T> v1, Vector256<T> v2, Vector256<T> v3,
            Vector256<T> first, Vector256<T> second)
        {
            ref byte into = ref Unsafe.AddByteOffset(ref block, row / (nuint)(Unsafe.SizeOf<T>() * 8));
            uint a = Vector256.LessThanOrEqual(v0 - first, second).ExtractMostSignificantBits();
            uint b = Vector256.LessThanOrEqual(v1 - first, second).ExtractMostSignificantBits();
            uint c = Vector256.LessThanOrEqual(v2 - first, second).ExtractMostSignificantBits();
            uint d = Vector256.LessThanOrEqual(v3 - first, second).ExtractMostSignificantBits();
            if (Unsafe.SizeOf<T>() == 1)
            {
                Unsafe.WriteUnaligned(ref into, a);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref into, 4), b);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref into, 8), c);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref into, 12), d);
            }
            else if (Unsafe.SizeOf<T>() == 2)
            {
                Unsafe.WriteUnaligned(ref into, (ushort)a);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref into, 2), (ushort)b);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref into, 4), (ushort)c);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref into, 6), (ushort)d);
            }
            else if (Unsafe.SizeOf<T>() == 4)
            {
                into = (byte)a;
                Unsafe.AddByteOffset(ref into, 1) = (byte)b;
                Unsafe.AddByteOffset(ref into, 2) = (byte)c;
                Unsafe.AddByteOffset(ref into, 3) = (byte)d;
            }
            else
            {
                into = (byte)(a | (b << 4));
                Unsafe.AddByteOffset(ref into, 1) = (byte)(c | (d << 4));
            }
        }
    }

    /// <summary>
    /// <see cref="UnpackWords{T}"/> over 512-bit vectors, a line in two registers, with what a row becomes left to the
    /// sink: each packed word is loaded once, its whole rows shifted out of the registers, and the row that reaches its
    /// last bit completed from the next word, which the next step starts from.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A shift takes its count from a vector, one operation where a count in the low lane of a register takes two. Bytes
    /// have no shift of their own: their 16-bit lanes are shifted, which brings bits of the neighbouring byte only above a
    /// whole row's width, where the mask clears them, and at the places the next word's bits take in the row across.
    /// </para>
    /// <para>
    /// Every load is a whole line, 128 bytes, and a block is <paramref name="bitWidth"/> of them. A block starts with the
    /// load of its first line, and each step loads the line at <see cref="WordStep.Next"/>, the next word's; the last word
    /// has no next, and its step loads its own line again, whose bits the row it ends does not take. So the loads of a block
    /// end where the block does, and those of the last one where the packed bytes do, whatever comes after them.
    /// </para>
    /// <para>A width equal to the element's packs a row as one word: no shift, no mask, no plan.</para>
    /// </remarks>
    /// <typeparam name="T">The unsigned element type.</typeparam>
    /// <typeparam name="TSink">What a row becomes.</typeparam>
    /// <param name="packed">The first packed word of the run.</param>
    /// <param name="bitWidth">Bits per value, from 1 to the element width.</param>
    /// <param name="output">The first byte of <paramref name="blocks"/> times what the sink writes of a block.</param>
    /// <param name="blocks">How many consecutive blocks.</param>
    /// <param name="first">The sink's first constant.</param>
    /// <param name="second">The sink's second constant.</param>
    private static void Lines512<T, TSink>(ref T packed, int bitWidth, ref byte output, int blocks, T first, T second)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        where TSink : struct, IRowSink<T>
    {
        Vector512<T> p = Vector512.Create(first);
        Vector512<T> q = Vector512.Create(second);
        nuint packedBytes = (nuint)(LineBytes * bitWidth);
        ref byte source = ref Unsafe.As<T, byte>(ref packed);
        if (bitWidth == Unsafe.SizeOf<T>() * 8)
        {
            for (int block = 0; block < blocks; block++)
            {
                for (int row = 0; row < bitWidth; row++)
                {
                    ref byte line = ref Unsafe.AddByteOffset(ref source, (nuint)(row * LineBytes));
                    TSink.Write(
                        ref output, (nuint)(RowDestination(row) * Unsafe.SizeOf<T>()),
                        Vector512.LoadUnsafe(ref line).As<byte, T>(), Vector512.LoadUnsafe(ref line, 64).As<byte, T>(), p, q);
                }

                source = ref Unsafe.AddByteOffset(ref source, packedBytes);
                output = ref Unsafe.AddByteOffset(ref output, TSink.BlockBytes);
            }

            return;
        }

        WordPlan plan = WordPlanOf<T>(bitWidth);
        Vector512<T> mask = Vector512.Create(Mask<T>(bitWidth));
        ref WordStep words = ref MemoryMarshal.GetArrayDataReference(plan.Steps);
        ref WordStep lastWord = ref Unsafe.Add(ref words, plan.Steps.Length);
        ref WholeRow rows = ref MemoryMarshal.GetArrayDataReference(plan.Rows);
        for (int block = 0; block < blocks; block++)
        {
            Vector512<T> c0 = Vector512.LoadUnsafe(ref source).As<byte, T>();
            Vector512<T> c1 = Vector512.LoadUnsafe(ref source, 64).As<byte, T>();
            ref WholeRow row = ref rows;
            for (ref WordStep word = ref words; Unsafe.IsAddressLessThan(ref word, ref lastWord); word = ref Unsafe.Add(ref word, 1))
            {
                // A word's whole rows follow the word before's in the plan, so the row runs on from word to word.
                ref WholeRow lastRow = ref Unsafe.Add(ref rows, word.EndRow);
                for (; Unsafe.IsAddressLessThan(ref row, ref lastRow); row = ref Unsafe.Add(ref row, 1))
                {
                    Vector512<T> down = Counts512<T>(row.Right);
                    TSink.Write(ref output, (nuint)row.Destination, Down(c0, down) & mask, Down(c1, down) & mask, p, q);
                }

                ref byte next = ref Unsafe.AddByteOffset(ref source, word.Next);
                Vector512<T> n0 = Vector512.LoadUnsafe(ref next).As<byte, T>();
                Vector512<T> n1 = Vector512.LoadUnsafe(ref next, 64).As<byte, T>();
                Vector512<T> right = Counts512<T>(word.Right);
                Vector512<T> left = Counts512<T>(word.Left);
                if (typeof(T) == typeof(byte))
                {
                    Vector512<T> upper = Vector512.Create(word.Upper).As<byte, T>();
                    TSink.Write(
                        ref output, (nuint)word.Destination,
                        Vector512.ConditionalSelect(upper, Up(n0, left), Down(c0, right)) & mask,
                        Vector512.ConditionalSelect(upper, Up(n1, left), Down(c1, right)) & mask, p, q);
                }
                else
                {
                    TSink.Write(
                        ref output, (nuint)word.Destination,
                        (Down(c0, right) | Up(n0, left)) & mask, (Down(c1, right) | Up(n1, left)) & mask, p, q);
                }

                c0 = n0;
                c1 = n1;
            }

            source = ref Unsafe.AddByteOffset(ref source, packedBytes);
            output = ref Unsafe.AddByteOffset(ref output, TSink.BlockBytes);
        }
    }

    /// <summary><see cref="Lines512{T, TSink}"/> over 256-bit vectors, a line in four registers.</summary>
    /// <remarks>
    /// AVX2 shifts 32-bit and 64-bit lanes by a vector of counts and 16-bit lanes by a count in a register only, which is
    /// made once a row.
    /// </remarks>
    /// <inheritdoc cref="Lines512{T, TSink}"/>
    private static void Lines256<T, TSink>(ref T packed, int bitWidth, ref byte output, int blocks, T first, T second)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        where TSink : struct, IRowSink<T>
    {
        Vector256<T> p = Vector256.Create(first);
        Vector256<T> q = Vector256.Create(second);
        nuint packedBytes = (nuint)(LineBytes * bitWidth);
        ref byte source = ref Unsafe.As<T, byte>(ref packed);
        if (bitWidth == Unsafe.SizeOf<T>() * 8)
        {
            for (int block = 0; block < blocks; block++)
            {
                for (int row = 0; row < bitWidth; row++)
                {
                    ref byte line = ref Unsafe.AddByteOffset(ref source, (nuint)(row * LineBytes));
                    TSink.Write(
                        ref output, (nuint)(RowDestination(row) * Unsafe.SizeOf<T>()),
                        Vector256.LoadUnsafe(ref line).As<byte, T>(), Vector256.LoadUnsafe(ref line, 32).As<byte, T>(),
                        Vector256.LoadUnsafe(ref line, 64).As<byte, T>(), Vector256.LoadUnsafe(ref line, 96).As<byte, T>(), p, q);
                }

                source = ref Unsafe.AddByteOffset(ref source, packedBytes);
                output = ref Unsafe.AddByteOffset(ref output, TSink.BlockBytes);
            }

            return;
        }

        WordPlan plan = WordPlanOf<T>(bitWidth);
        Vector256<T> mask = Vector256.Create(Mask<T>(bitWidth));
        ref WordStep words = ref MemoryMarshal.GetArrayDataReference(plan.Steps);
        ref WordStep lastWord = ref Unsafe.Add(ref words, plan.Steps.Length);
        ref WholeRow rows = ref MemoryMarshal.GetArrayDataReference(plan.Rows);
        for (int block = 0; block < blocks; block++)
        {
            Vector256<T> c0 = Vector256.LoadUnsafe(ref source).As<byte, T>();
            Vector256<T> c1 = Vector256.LoadUnsafe(ref source, 32).As<byte, T>();
            Vector256<T> c2 = Vector256.LoadUnsafe(ref source, 64).As<byte, T>();
            Vector256<T> c3 = Vector256.LoadUnsafe(ref source, 96).As<byte, T>();
            ref WholeRow row = ref rows;
            for (ref WordStep word = ref words; Unsafe.IsAddressLessThan(ref word, ref lastWord); word = ref Unsafe.Add(ref word, 1))
            {
                ref WholeRow lastRow = ref Unsafe.Add(ref rows, word.EndRow);
                for (; Unsafe.IsAddressLessThan(ref row, ref lastRow); row = ref Unsafe.Add(ref row, 1))
                {
                    Vector256<T> down = Counts256<T>(row.Right);
                    TSink.Write(
                        ref output, (nuint)row.Destination,
                        Down(c0, down) & mask, Down(c1, down) & mask, Down(c2, down) & mask, Down(c3, down) & mask, p, q);
                }

                ref byte next = ref Unsafe.AddByteOffset(ref source, word.Next);
                Vector256<T> n0 = Vector256.LoadUnsafe(ref next).As<byte, T>();
                Vector256<T> n1 = Vector256.LoadUnsafe(ref next, 32).As<byte, T>();
                Vector256<T> n2 = Vector256.LoadUnsafe(ref next, 64).As<byte, T>();
                Vector256<T> n3 = Vector256.LoadUnsafe(ref next, 96).As<byte, T>();
                Vector256<T> right = Counts256<T>(word.Right);
                Vector256<T> left = Counts256<T>(word.Left);
                if (typeof(T) == typeof(byte))
                {
                    Vector256<T> upper = Vector256.Create(word.Upper).As<byte, T>();
                    TSink.Write(
                        ref output, (nuint)word.Destination,
                        Vector256.ConditionalSelect(upper, Up(n0, left), Down(c0, right)) & mask,
                        Vector256.ConditionalSelect(upper, Up(n1, left), Down(c1, right)) & mask,
                        Vector256.ConditionalSelect(upper, Up(n2, left), Down(c2, right)) & mask,
                        Vector256.ConditionalSelect(upper, Up(n3, left), Down(c3, right)) & mask, p, q);
                }
                else
                {
                    TSink.Write(
                        ref output, (nuint)word.Destination,
                        (Down(c0, right) | Up(n0, left)) & mask, (Down(c1, right) | Up(n1, left)) & mask,
                        (Down(c2, right) | Up(n2, left)) & mask, (Down(c3, right) | Up(n3, left)) & mask, p, q);
                }

                c0 = n0;
                c1 = n1;
                c2 = n2;
                c3 = n3;
            }

            source = ref Unsafe.AddByteOffset(ref source, packedBytes);
            output = ref Unsafe.AddByteOffset(ref output, TSink.BlockBytes);
        }
    }

    // A count in every lane a shift takes it from: 16-bit lanes for bytes, which are shifted by those.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<T> Counts512<T>(int count)
        where T : unmanaged =>
        Unsafe.SizeOf<T>() switch
        {
            8 => Vector512.Create((ulong)(uint)count).As<ulong, T>(),
            4 => Vector512.Create(count).As<int, T>(),
            _ => Vector512.Create((ushort)count).As<ushort, T>(),
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<T> Down<T>(Vector512<T> value, Vector512<T> counts)
        where T : unmanaged =>
        Unsafe.SizeOf<T>() switch
        {
            8 => Avx512F.ShiftRightLogicalVariable(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>(),
            4 => Avx512F.ShiftRightLogicalVariable(value.AsUInt32(), counts.AsUInt32()).As<uint, T>(),
            _ => Avx512BW.ShiftRightLogicalVariable(value.AsUInt16(), counts.AsUInt16()).As<ushort, T>(),
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<T> Up<T>(Vector512<T> value, Vector512<T> counts)
        where T : unmanaged =>
        Unsafe.SizeOf<T>() switch
        {
            8 => Avx512F.ShiftLeftLogicalVariable(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>(),
            4 => Avx512F.ShiftLeftLogicalVariable(value.AsUInt32(), counts.AsUInt32()).As<uint, T>(),
            _ => Avx512BW.ShiftLeftLogicalVariable(value.AsUInt16(), counts.AsUInt16()).As<ushort, T>(),
        };

    // As Counts512, or the count alone in the low lane for the 16-bit shifts of AVX2.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<T> Counts256<T>(int count)
        where T : unmanaged =>
        Unsafe.SizeOf<T>() switch
        {
            8 => Vector256.Create((ulong)(uint)count).As<ulong, T>(),
            4 => Vector256.Create(count).As<int, T>(),
            _ => Vector256.CreateScalar(count).As<int, T>(),
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<T> Down<T>(Vector256<T> value, Vector256<T> counts)
        where T : unmanaged =>
        Unsafe.SizeOf<T>() switch
        {
            8 => Avx2.ShiftRightLogicalVariable(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>(),
            4 => Avx2.ShiftRightLogicalVariable(value.AsUInt32(), counts.AsUInt32()).As<uint, T>(),
            _ => Avx2.ShiftRightLogical(value.AsUInt16(), counts.GetLower().AsUInt16()).As<ushort, T>(),
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<T> Up<T>(Vector256<T> value, Vector256<T> counts)
        where T : unmanaged =>
        Unsafe.SizeOf<T>() switch
        {
            8 => Avx2.ShiftLeftLogicalVariable(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>(),
            4 => Avx2.ShiftLeftLogicalVariable(value.AsUInt32(), counts.AsUInt32()).As<uint, T>(),
            _ => Avx2.ShiftLeftLogical(value.AsUInt16(), counts.GetLower().AsUInt16()).As<ushort, T>(),
        };
}
