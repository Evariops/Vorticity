using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Types;

namespace Vorticity.Compute;

/// <summary>
/// A predicate answered once per distinct value of a dictionary and spread over its rows by their
/// codes: each row's verdict is the one its code names, and a null row's is unknown.
/// </summary>
/// <remarks>
/// <para>
/// The work per row is one indirection through a table of a byte per value, which the scalar loop
/// pays with a load, a bounds check and a store. With AVX-512 VBMI a dictionary of up to 128
/// values is its table in one or two registers, and a byte permute looks up 64 rows at once
/// (`vpermb`, or `vpermi2b` for the second 64): the codes are narrowed to bytes, the largest of the
/// valid rows' is held against the dictionary's length, and the nulls take unknown from their
/// validity word.
/// </para>
/// <para>
/// A null row's code may be anything: a writer that leaves it as it was, or a decoder that never
/// wrote it. It is never held to the dictionary, and its lookup, whatever it finds, is thrown away.
/// </para>
/// <para>
/// The codes are read unsigned at their own width. A negative signed code reads as one at or above
/// half the width's range, so the limit a signed code is held to is the smaller of the dictionary's
/// length and that half: a negative code is outside the dictionary as it is when read signed.
/// </para>
/// </remarks>
internal static class CodeAnswers
{
    /// <summary>Spreads <paramref name="answers"/> over the rows by their codes.</summary>
    /// <param name="answers">One verdict per value of the dictionary.</param>
    /// <param name="codes">One code per row, at <paramref name="codesPType"/>'s width.</param>
    /// <param name="codesPType">The codes' physical type, any integer.</param>
    /// <param name="validity">The rows' validity bitmap; ignored when <paramref name="allValid"/>.</param>
    /// <param name="validityOffset">The bit of row 0 in <paramref name="validity"/>.</param>
    /// <param name="allValid">Whether no row is null.</param>
    /// <param name="destination">One verdict per row.</param>
    /// <returns>
    /// -1, or the first valid row whose code names no value, before which every row is answered:
    /// the caller reports it. A null row's code is never held to the dictionary.
    /// </returns>
    internal static int Expand(
        ReadOnlySpan<byte> answers, ReadOnlySpan<byte> codes, PType codesPType,
        ReadOnlySpan<byte> validity, int validityOffset, bool allValid, Span<byte> destination)
    {
        bool signed = codesPType.IsSignedInteger();
        return codesPType.ByteWidth() switch
        {
            1 => Expand<byte>(answers, codes, signed, validity, validityOffset, allValid, destination),
            2 => Expand<ushort>(answers, codes, signed, validity, validityOffset, allValid, destination),
            4 => Expand<uint>(answers, codes, signed, validity, validityOffset, allValid, destination),
            _ => Expand<ulong>(answers, codes, signed, validity, validityOffset, allValid, destination),
        };
    }

    private static int Expand<T>(
        ReadOnlySpan<byte> answers, ReadOnlySpan<byte> codeBytes, bool signed,
        ReadOnlySpan<byte> validity, int validityOffset, bool allValid, Span<byte> destination)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        int rows = destination.Length;
        ReadOnlySpan<T> codes = MemoryMarshal.Cast<byte, T>(codeBytes)[..rows];

        // Past this, a code names no value: the dictionary's end, or for a signed code the first
        // one that reads negative.
        ulong limit = (ulong)answers.Length;
        if (signed)
        {
            limit = Math.Min(limit, 1UL << ((Unsafe.SizeOf<T>() * 8) - 1));
        }

        int row = 0;
        if (answers.Length <= 128 && WordBytes.IsAccelerated && Avx512Vbmi.IsSupported)
        {
            row = allValid
                ? Permuted<T, AllValid>(answers, codes, limit, validity, validityOffset, destination, out int bad)
                : Permuted<T, SomeNull>(answers, codes, limit, validity, validityOffset, destination, out bad);
            if (bad >= 0)
            {
                return bad;
            }
        }
        else if (Unsafe.SizeOf<T>() == 1 && answers.Length <= 16 && limit > 0 && WordBytes.IsAccelerated128)
        {
            // Without VBMI: a dictionary of sixteen values or fewer coded in bytes, sixteen rows a byte shuffle.
            row = Shuffled(answers, MemoryMarshal.AsBytes(codes), (byte)limit, validity, validityOffset, allValid, destination);
        }
        else if (Unsafe.SizeOf<T>() <= 4 && answers.Length <= GatheredAnswers && limit > 0 && Avx2.IsSupported && WordBytes.IsAccelerated128)
        {
            // Without VBMI, a larger dictionary or wider codes: sixteen rows two gathers of AVX2.
            row = Gathered(answers, codes, (uint)limit, validity, validityOffset, allValid, destination);
        }

        // Every row answered by vectors: the loops below are not called for none, which would profile them as loops that
        // never turn. Called for nothing at every batch whose length is a multiple of the vectors', the runtime compiled
        // them for that, and a dictionary past the tables later took 0.81 ns a row with nulls where they take 0.31.
        if (row == rows)
        {
            return -1;
        }

        if (limit == 0)
        {
            return Rows(answers, codes, limit, validity, validityOffset, allValid, destination, row, rows);
        }

        return allValid
            ? Dense(answers, codes, limit, destination, row, rows)
            : Clamped(answers, codes, limit, validity, validityOffset, destination, row, rows);
    }

    /// <summary>
    /// The rows of a dictionary of sixteen values or fewer coded in bytes, sixteen rows a 128-bit byte shuffle of the
    /// answers by the codes (<c>pshufb</c> on x64, <c>tbl</c> on ARM64), the nulls made unknown from their bits; where AVX-512
    /// VBMI's permute is not, the rows took a load and a store each.
    /// </summary>
    /// <returns>
    /// The rows answered, a multiple of sixteen: the block where a valid row's code is at or past
    /// <paramref name="limit"/> is left to the scalar loops, which report it.
    /// </returns>
    private static int Shuffled(
        ReadOnlySpan<byte> answers, ReadOnlySpan<byte> codes, byte limit,
        ReadOnlySpan<byte> validity, int validityOffset, bool allValid, Span<byte> destination)
    {
        Span<byte> padded = stackalloc byte[16];
        answers.CopyTo(padded);
        Vector128<byte> table = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(padded));
        Vector128<byte> top = Vector128.Create(limit);
        Vector128<byte> lowest = Vector128.Create((byte)(limit - 1));
        Vector128<byte> unknown = Vector128.Create(Trilean.Unknown);
        ref byte code0 = ref MemoryMarshal.GetReference(codes);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int rows = destination.Length;
        int row = 0;
        for (; row <= rows - 16; row += 16)
        {
            Vector128<byte> code = Vector128.LoadUnsafe(ref code0, (nuint)row);
            Vector128<byte> past = Vector128.GreaterThanOrEqual(code, top);
            Vector128<byte> nulls = allValid ? Vector128<byte>.Zero : WordBytes.Clear128((ushort)BitWords.Load(validity, validityOffset + row));
            if ((past & ~nulls) != Vector128<byte>.Zero)
            {
                break;
            }

            // A null row's code may be anything: it is held to the table before the lookup, and its verdict is unknown.
            Vector128<byte> looked = Vector128.Min(code, lowest);
            Vector128<byte> verdicts = Ssse3.IsSupported ? Ssse3.Shuffle(table, looked) : AdvSimd.Arm64.VectorTableLookup(table, looked);
            Vector128.ConditionalSelect(nulls, unknown, verdicts).StoreUnsafe(ref into, (nuint)row);
        }

        return row;
    }

    /// <summary>The most answers <see cref="Gathered"/> copies to the stack to gather from: 4 KiB.</summary>
    private const int GatheredAnswers = 4_096;

    /// <summary>
    /// The rows of a dictionary of at most <see cref="GatheredAnswers"/> values coded in 32 bits or fewer, sixteen rows
    /// two gathers of eight on AVX2: each code held to the table, its answer gathered as the low byte of four read from
    /// it (the answers copied to the stack with room past the last), the nulls made unknown from their bits; where
    /// AVX-512 VBMI's permute is not, the rows took a load and a store each.
    /// </summary>
    /// <returns>
    /// The rows answered, a multiple of sixteen: the block where a valid row's code is at or past
    /// <paramref name="limit"/> is left to the scalar loops, which report it.
    /// </returns>
    private static unsafe int Gathered<T>(
        ReadOnlySpan<byte> answers, ReadOnlySpan<T> codes, uint limit,
        ReadOnlySpan<byte> validity, int validityOffset, bool allValid, Span<byte> destination)
        where T : unmanaged
    {
        Span<byte> padded = stackalloc byte[answers.Length + sizeof(int)];
        answers.CopyTo(padded);
        Vector256<uint> top = Vector256.Create(limit);
        Vector256<uint> lowest = Vector256.Create(limit - 1);
        Vector256<uint> lowByte = Vector256.Create(0xFFu);
        Vector128<byte> unknown = Vector128.Create(Trilean.Unknown);
        ref T code0 = ref MemoryMarshal.GetReference(codes);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int rows = destination.Length;
        int row = 0;
        fixed (byte* table = padded)
        {
            for (; row <= rows - 16; row += 16)
            {
                Vector256<uint> first = Codes8(ref Unsafe.Add(ref code0, row));
                Vector256<uint> second = Codes8(ref Unsafe.Add(ref code0, row + 8));
                Vector128<byte> past = Bytes(Vector256.GreaterThanOrEqual(first, top), Vector256.GreaterThanOrEqual(second, top));
                Vector128<byte> nulls = allValid ? Vector128<byte>.Zero : WordBytes.Clear128((ushort)BitWords.Load(validity, validityOffset + row));
                if ((past & ~nulls) != Vector128<byte>.Zero)
                {
                    break;
                }

                // A null row's code may be anything: it is held to the table before the gather, and its verdict is unknown.
                Vector256<uint> low = Avx2.GatherVector256((int*)table, Vector256.Min(first, lowest).AsInt32(), 1).AsUInt32() & lowByte;
                Vector256<uint> high = Avx2.GatherVector256((int*)table, Vector256.Min(second, lowest).AsInt32(), 1).AsUInt32() & lowByte;
                Vector128.ConditionalSelect(nulls, unknown, Bytes(low, high)).StoreUnsafe(ref into, (nuint)row);
            }
        }

        return row;
    }

    /// <summary>Eight codes at <paramref name="code"/>, of 32 bits or fewer, zero-extended to 32-bit lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Codes8<T>(ref T code)
        where T : unmanaged
    {
        if (Unsafe.SizeOf<T>() == 4)
        {
            return Vector256.LoadUnsafe(ref Unsafe.As<T, uint>(ref code));
        }

        if (Unsafe.SizeOf<T>() == 2)
        {
            return Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref Unsafe.As<T, ushort>(ref code))).AsUInt32();
        }

        // Eight bytes and no more: a sixteen-byte load could reach past the last row.
        return Avx2.ConvertToVector256Int32(
            Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<T, byte>(ref code))).AsByte()).AsUInt32();
    }

    /// <summary>The low bytes of sixteen 32-bit lanes, in their order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Bytes(Vector256<uint> first, Vector256<uint> second) =>
        Vector128.Narrow(
            Vector128.Narrow(first.GetLower(), first.GetUpper()),
            Vector128.Narrow(second.GetLower(), second.GetUpper()));

    /// <summary>Rows <c>[from, to)</c> of a column without nulls, a load and a store each.</summary>
    /// <returns>-1, or the first row whose code is past the limit.</returns>
    private static int Dense<T>(
        ReadOnlySpan<byte> answers, ReadOnlySpan<T> codes, ulong limit, Span<byte> destination, int from, int to)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        ref T code0 = ref MemoryMarshal.GetReference(codes);
        ref byte answer0 = ref MemoryMarshal.GetReference(answers);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        for (int row = from; row < to; row++)
        {
            ulong code = ulong.CreateTruncating(Unsafe.Add(ref code0, row));
            if (code >= limit)
            {
                return row;
            }

            Unsafe.Add(ref into, row) = Unsafe.Add(ref answer0, (nint)code);
        }

        return -1;
    }

    /// <summary>
    /// Rows <c>[from, to)</c> of a column with nulls, without a branch on the validity: every row
    /// looks its code up, a code past the limit clamped to the first value, and the nulls are then
    /// made unknown from their words. A row whose code was clamped is looked for among the valid
    /// rows only when there was one, and reported if it is there.
    /// </summary>
    /// <remarks>
    /// The clamp is a branch, which a code within the dictionary always takes the same way: as a select, the load of each
    /// answer waited on the compare, 0.80 ns a row of 300 values against 0.45. And a null row's code past the dictionary
    /// no longer answers every row a second time: the rows were looked up again one at a time, 2 ns a row where a valid
    /// row's code was never past.
    /// </remarks>
    /// <returns>-1, or the first valid row whose code is past the limit.</returns>
    private static int Clamped<T>(
        ReadOnlySpan<byte> answers, ReadOnlySpan<T> codes, ulong limit,
        ReadOnlySpan<byte> validity, int validityOffset, Span<byte> destination, int from, int to)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        ref T code0 = ref MemoryMarshal.GetReference(codes);
        ref byte answer0 = ref MemoryMarshal.GetReference(answers);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        bool outside = false;
        for (int row = from; row < to; row++)
        {
            ulong code = ulong.CreateTruncating(Unsafe.Add(ref code0, row));
            if (code >= limit)
            {
                outside = true;
                code = 0;
            }

            Unsafe.Add(ref into, row) = Unsafe.Add(ref answer0, (nint)code);
        }

        if (outside && FirstValidPast(codes, limit, validity, validityOffset, from, to) >= 0)
        {
            // The rows before it answered as the contract has them, nulls unknown: the reader reports the row.
            return Rows(answers, codes, limit, validity, validityOffset, allValid: false, destination, from, to);
        }

        ComparisonKernels.MarkUnknown(validity, validityOffset + from, destination[from..to]);
        return -1;
    }

    /// <summary>The first valid row of <c>[from, to)</c> whose code is past the limit, or -1: the codes read, nothing written.</summary>
    private static int FirstValidPast<T>(
        ReadOnlySpan<T> codes, ulong limit, ReadOnlySpan<byte> validity, int validityOffset, int from, int to)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        for (int row = from; row < to; row++)
        {
            if (ulong.CreateTruncating(codes[row]) >= limit)
            {
                int at = validityOffset + row;
                if (((validity[at >> 3] >> (at & 7)) & 1) != 0)
                {
                    return row;
                }
            }
        }

        return -1;
    }

    /// <summary>
    /// Whole blocks of 64 rows by byte permutes of the answers, until a block holds a code past the
    /// limit: that block is answered row by row, which finds the row, or passes it when every
    /// such code is a null row's.
    /// </summary>
    /// <returns>The rows answered, a multiple of 64.</returns>
    private static int Permuted<T, TValid>(
        ReadOnlySpan<byte> answers, ReadOnlySpan<T> codes, ulong limit,
        ReadOnlySpan<byte> validity, int validityOffset, Span<byte> destination, out int bad)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        where TValid : struct, IValidity
    {
        // The table, the answers padded to two registers; a padding entry is never selected.
        Span<byte> table = stackalloc byte[128];
        table.Clear();
        answers.CopyTo(table);
        Vector512<byte> low = Vector512.Create<byte>(table[..64]);
        Vector512<byte> high = Vector512.Create<byte>(table[64..]);
        bool two = answers.Length > 64;

        // A block's codes pass when none exceeds the last code in range; a limit of 0, an empty
        // dictionary, passes none.
        Vector512<T> last = Vector512.Create(T.CreateTruncating(limit == 0 ? 0 : limit - 1));
        bool none = limit == 0;
        WordBytes spread = WordBytes.Create();
        Vector512<byte> unknown = Vector512.Create(Trilean.Unknown);
        ref T from = ref MemoryMarshal.GetReference(codes);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int rows = destination.Length;
        int row = 0;
        bad = -1;
        for (; row <= rows - 64; row += 64)
        {
            // A null row's code may be anything: it is left out of the greatest, and its lookup is thrown away.
            ulong valid = TValid.All ? ulong.MaxValue : BitWords.Load(validity, validityOffset + row);
            Vector512<byte> index = Narrowed<T, TValid>(ref Unsafe.Add(ref from, row), spread, valid, out Vector512<T> greatest);
            if (none || Vector512.GreaterThanAny(greatest, last))
            {
                bad = Rows(answers, codes, limit, validity, validityOffset, TValid.All, destination, row, row + 64);
                if (bad >= 0)
                {
                    return row;
                }

                continue;
            }

            Vector512<byte> verdicts = two
                ? Avx512Vbmi.PermuteVar64x8x2(low, index, high)
                : Avx512Vbmi.PermuteVar64x8(low, index);
            if (!TValid.All)
            {
                verdicts = Vector512.ConditionalSelect(spread.Clear(valid), unknown, verdicts);
            }

            verdicts.StoreUnsafe(ref into, (nuint)row);
        }

        return row;
    }

    /// <summary>
    /// Sixty-four codes as bytes, their low bits, and the largest of those of the valid rows at their own width, the rows
    /// <paramref name="valid"/> sets unless every row is valid.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Narrowed<T, TValid>(ref T at, in WordBytes spread, ulong valid, out Vector512<T> greatest)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        where TValid : struct, IValidity
    {
        if (typeof(T) == typeof(byte))
        {
            Vector512<byte> bytes = Vector512.LoadUnsafe(ref Unsafe.As<T, byte>(ref at));
            greatest = (TValid.All ? bytes : bytes & spread.Lanes<byte>(valid, 0)).As<byte, T>();
            return bytes;
        }

        if (typeof(T) == typeof(ushort))
        {
            ref ushort first = ref Unsafe.As<T, ushort>(ref at);
            Vector512<ushort> a = Vector512.LoadUnsafe(ref first);
            Vector512<ushort> b = Vector512.LoadUnsafe(ref first, 32);
            greatest = (TValid.All
                ? Vector512.Max(a, b)
                : Vector512.Max(a & spread.Lanes<ushort>(valid, 0), b & spread.Lanes<ushort>(valid, 1))).As<ushort, T>();
            return Vector512.Narrow(a, b);
        }

        if (typeof(T) == typeof(uint))
        {
            ref uint first = ref Unsafe.As<T, uint>(ref at);
            Vector512<uint> a = Vector512.LoadUnsafe(ref first);
            Vector512<uint> b = Vector512.LoadUnsafe(ref first, 16);
            Vector512<uint> c = Vector512.LoadUnsafe(ref first, 32);
            Vector512<uint> d = Vector512.LoadUnsafe(ref first, 48);
            greatest = (TValid.All
                ? Vector512.Max(Vector512.Max(a, b), Vector512.Max(c, d))
                : Vector512.Max(
                    Vector512.Max(a & spread.Lanes<uint>(valid, 0), b & spread.Lanes<uint>(valid, 1)),
                    Vector512.Max(c & spread.Lanes<uint>(valid, 2), d & spread.Lanes<uint>(valid, 3)))).As<uint, T>();
            return Vector512.Narrow(Vector512.Narrow(a, b), Vector512.Narrow(c, d));
        }

        ref ulong word = ref Unsafe.As<T, ulong>(ref at);
        Vector512<ulong> w0 = Vector512.LoadUnsafe(ref word);
        Vector512<ulong> w1 = Vector512.LoadUnsafe(ref word, 8);
        Vector512<ulong> w2 = Vector512.LoadUnsafe(ref word, 16);
        Vector512<ulong> w3 = Vector512.LoadUnsafe(ref word, 24);
        Vector512<ulong> w4 = Vector512.LoadUnsafe(ref word, 32);
        Vector512<ulong> w5 = Vector512.LoadUnsafe(ref word, 40);
        Vector512<ulong> w6 = Vector512.LoadUnsafe(ref word, 48);
        Vector512<ulong> w7 = Vector512.LoadUnsafe(ref word, 56);
        greatest = (TValid.All
            ? Vector512.Max(
                Vector512.Max(Vector512.Max(w0, w1), Vector512.Max(w2, w3)),
                Vector512.Max(Vector512.Max(w4, w5), Vector512.Max(w6, w7)))
            : Vector512.Max(
                Vector512.Max(
                    Vector512.Max(w0 & spread.Lanes<ulong>(valid, 0), w1 & spread.Lanes<ulong>(valid, 1)),
                    Vector512.Max(w2 & spread.Lanes<ulong>(valid, 2), w3 & spread.Lanes<ulong>(valid, 3))),
                Vector512.Max(
                    Vector512.Max(w4 & spread.Lanes<ulong>(valid, 4), w5 & spread.Lanes<ulong>(valid, 5)),
                    Vector512.Max(w6 & spread.Lanes<ulong>(valid, 6), w7 & spread.Lanes<ulong>(valid, 7))))).As<ulong, T>();
        return Vector512.Narrow(
            Vector512.Narrow(Vector512.Narrow(w0, w1), Vector512.Narrow(w2, w3)),
            Vector512.Narrow(Vector512.Narrow(w4, w5), Vector512.Narrow(w6, w7)));
    }

    /// <summary>Whether every row of a column is valid, as a type, so that the loops of a column without nulls test no bit.</summary>
    private interface IValidity
    {
        /// <summary>Whether every row is valid.</summary>
        static abstract bool All { get; }
    }

    private readonly struct AllValid : IValidity
    {
        public static bool All => true;
    }

    private readonly struct SomeNull : IValidity
    {
        public static bool All => false;
    }

    /// <summary>
    /// Rows <c>[from, to)</c> one at a time, the codes' width resolved and the validity read as
    /// bits rather than through a switch per row.
    /// </summary>
    /// <returns>-1, or the first valid row whose code is past the limit.</returns>
    private static int Rows<T>(
        ReadOnlySpan<byte> answers, ReadOnlySpan<T> codes, ulong limit,
        ReadOnlySpan<byte> validity, int validityOffset, bool allValid, Span<byte> destination, int from, int to)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        for (int row = from; row < to; row++)
        {
            if (!allValid)
            {
                int at = validityOffset + row;
                if (((validity[at >> 3] >> (at & 7)) & 1) == 0)
                {
                    destination[row] = Trilean.Unknown;
                    continue;
                }
            }

            ulong code = ulong.CreateTruncating(codes[row]);
            if (code >= limit)
            {
                return row;
            }

            destination[row] = answers[(int)code];
        }

        return -1;
    }
}
