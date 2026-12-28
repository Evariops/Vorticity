using System;
using System.Diagnostics.CodeAnalysis;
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
/// Without VBMI, a dictionary of up to 256 values is tables of sixteen answers, looked up by a byte
/// shuffle of the codes' low four bits (`vpshufb` on AVX2, 32 rows a step; `pshufb` or ARM64's `tbl`
/// at 128 bits, 16 rows), the tables' results chosen between by the codes' higher bits. Past that,
/// a load and a store a row, but for a dictionary of 4,096 values or fewer with nulls on AVX2, which
/// gathers its answers.
/// </para>
/// <para>
/// A table may hold a bit a value instead: the codes past their low three bits look a byte of eight
/// answers up, and those three bits choose among them. No answer unknown, as every comparison's over
/// values without a null, one table of sixteen bytes then answers 128 values and two answer 256,
/// where answers of a byte take eight and sixteen. And with VBMI, two registers answer 1,024 values
/// and four 2,048, as many again telling the unknown answers when there are any.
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
        else if (rows >= 64 && answers.Length <= PermutedBits && limit > 0 && Unsafe.SizeOf<T>() <= 4 && WordBytes.IsAccelerated && Avx512Vbmi.IsSupported)
        {
            row = allValid
                ? Bits512<T, AllValid>(answers, codes, limit, validity, validityOffset, destination, out int bad)
                : Bits512<T, SomeNull>(answers, codes, limit, validity, validityOffset, destination, out bad);
            if (bad >= 0)
            {
                return bad;
            }
        }
        else if (answers.Length <= LookedAnswers && limit > 0 && Avx2.IsSupported)
        {
            row = allValid
                ? Looked256<T, AllValid>(answers, codes, limit, validity, validityOffset, destination, out int bad)
                : Looked256<T, SomeNull>(answers, codes, limit, validity, validityOffset, destination, out bad);
            if (bad >= 0)
            {
                return bad;
            }
        }
        else if (limit > 0 && WordBytes.IsAccelerated128 && (answers.Length <= 128
            || (answers.Length <= LookedAnswers && (Unsafe.SizeOf<T>() == 1 || !allValid || !answers.Contains(Trilean.Unknown)))))
        {
            // Sixteen tables of answers a byte each at 128 bits cost more than a load and a store a row of codes wider than a
            // byte, every row valid: 0.30 to 0.35 ns a row against 0.28; a byte's code, nulls, or two tables of bits, and
            // they cost less.
            row = allValid
                ? Looked128<T, AllValid>(answers, codes, limit, validity, validityOffset, destination, out int bad)
                : Looked128<T, SomeNull>(answers, codes, limit, validity, validityOffset, destination, out bad);
            if (bad >= 0)
            {
                return bad;
            }
        }
        else if (!allValid && Unsafe.SizeOf<T>() <= 4 && answers.Length <= GatheredAnswers && limit > 0 && Avx2.IsSupported && WordBytes.IsAccelerated128)
        {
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

    /// <summary>The most answers <see cref="Looked256"/> and <see cref="Looked128"/> look up: sixteen tables of sixteen, or two of bits.</summary>
    private const int LookedAnswers = 256;

    /// <summary>The answers up to which tables of a byte each, two at most, cost no more than the table of a bit each.</summary>
    private const int FewAnswers = 32;

    /// <summary>The most answers <see cref="Bits512"/> looks up, a bit each in four registers.</summary>
    private const int PermutedBits = 2_048;

    /// <summary>
    /// The answers, none unknown, as two tables of sixteen bytes, a bit a value, then the byte of one bit each value of three
    /// bits chooses, twice over: what <see cref="OneOfBits"/> and <see cref="TwoOfBits"/> look up.
    /// </summary>
    private static void BitTables(ReadOnlySpan<byte> answers, Span<byte> tables)
    {
        Span<ulong> words = MemoryMarshal.Cast<byte, ulong>(tables[..64]);
        words.Clear();
        Trilean.ToWords(answers, Trilean.True, equal: true, words);
        words[4..].Fill(BitOfThree);
    }

    /// <summary>The byte of bit <c>i</c> alone in byte <c>i</c>.</summary>
    private const ulong BitOfThree = 0x80_40_20_10_08_04_02_01;

    /// <summary>
    /// The rows of a dictionary of at most <see cref="LookedAnswers"/> values, 32 rows a step on AVX2: the codes narrowed to
    /// bytes, each byte's low four bits looked up by <c>vpshufb</c> in each table of sixteen answers the dictionary needs,
    /// the tables' results chosen between by the byte's higher bits, and the nulls made unknown from their bits.
    /// </summary>
    /// <returns>
    /// The rows answered, a multiple of 32; <paramref name="bad"/> the first valid row whose code is at or past
    /// <paramref name="limit"/>, or -1. A null row's code may be anything: its lookup is thrown away.
    /// </returns>
    [SkipLocalsInit]
    private static int Looked256<T, TValid>(
        ReadOnlySpan<byte> answers, ReadOnlySpan<T> codes, ulong limit,
        ReadOnlySpan<byte> validity, int validityOffset, Span<byte> destination, out int bad)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        where TValid : struct, IValidity
    {
        // The answers padded to the tables' sixteen bytes each: a padding entry is never a valid row's. Made here rather than
        // in the loop's method: a method that allocates on the stack is compiled once, fully but without the profile of its
        // calls, and the loop then kept its locals on the stack and called the validity's read at every step, 0.20 ns a row
        // of sixteen values with nulls at 128 bits where it takes 0.12.
        Span<byte> padded = stackalloc byte[LookedAnswers];
        if (answers.Length > FewAnswers && !answers.Contains(Trilean.Unknown))
        {
            BitTables(answers, padded);
            Tables256 bits = new Tables256(padded, 4);
            return answers.Length <= 128
                ? LookedRows256<T, OneOfBits, TValid>(answers, in bits, codes, limit, validity, validityOffset, destination, out bad)
                : LookedRows256<T, TwoOfBits, TValid>(answers, in bits, codes, limit, validity, validityOffset, destination, out bad);
        }

        int count = (int)BitOperations.RoundUpToPowerOf2((uint)(answers.Length + 15) >> 4);
        padded[answers.Length..(count * 16)].Clear();
        answers.CopyTo(padded);
        Tables256 tables = new Tables256(padded, count);
        return answers.Length switch
        {
            <= 16 => LookedRows256<T, One, TValid>(answers, in tables, codes, limit, validity, validityOffset, destination, out bad),
            <= 32 => LookedRows256<T, Two, TValid>(answers, in tables, codes, limit, validity, validityOffset, destination, out bad),
            <= 64 => LookedRows256<T, Four, TValid>(answers, in tables, codes, limit, validity, validityOffset, destination, out bad),
            <= 128 => LookedRows256<T, Eight, TValid>(answers, in tables, codes, limit, validity, validityOffset, destination, out bad),
            _ => LookedRows256<T, Sixteen, TValid>(answers, in tables, codes, limit, validity, validityOffset, destination, out bad),
        };
    }

    private static int LookedRows256<T, TTables, TValid>(
        ReadOnlySpan<byte> answers, in Tables256 tables, ReadOnlySpan<T> codes, ulong limit,
        ReadOnlySpan<byte> validity, int validityOffset, Span<byte> destination, out int bad)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        where TTables : struct, ITables
        where TValid : struct, IValidity
    {
        Vector256<T> top = Vector256.Create(T.CreateTruncating(limit - 1));
        Vector256<byte> unknown = Vector256.Create(Trilean.Unknown);
        Vector256<byte> nibble = Vector256.Create((byte)0x0F);
        ref T code0 = ref MemoryMarshal.GetReference(codes);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int rows = destination.Length;
        int row = 0;
        bad = -1;
        for (; row <= rows - 32; row += 32)
        {
            ulong valid = TValid.All ? ulong.MaxValue : BitWords.Load(validity, validityOffset + row);
            Vector256<byte> validBytes = TValid.All ? Vector256<byte>.AllBitsSet : WordBytes.Lanes256<byte>(valid);
            Vector256<byte> index = Narrowed256<T, TValid>(ref Unsafe.Add(ref code0, row), top, valid, validBytes, out bool past);
            if (past)
            {
                // A valid row's code names no value: the block row by row, which finds it.
                bad = Rows(answers, codes, limit, validity, validityOffset, TValid.All, destination, row, row + 32);
                return row;
            }

            Vector256<byte> verdicts = TTables.Look256(in tables, index & nibble, index);
            if (!TValid.All)
            {
                verdicts = Avx2.BlendVariable(unknown, verdicts, validBytes);
            }

            verdicts.StoreUnsafe(ref into, (nuint)row);
        }

        return row;
    }

    /// <summary>
    /// <see cref="Looked256"/> sixteen rows a step at 128 bits, where AVX2 is not: <c>pshufb</c> on x64, <c>tbl</c> on ARM64,
    /// the tables' results chosen between by compares and selects.
    /// </summary>
    [SkipLocalsInit]
    private static int Looked128<T, TValid>(
        ReadOnlySpan<byte> answers, ReadOnlySpan<T> codes, ulong limit,
        ReadOnlySpan<byte> validity, int validityOffset, Span<byte> destination, out int bad)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        where TValid : struct, IValidity
    {
        // The answers padded to the tables' sixteen bytes each: a padding entry is never a valid row's. Made here rather than
        // in the loop's method: a method that allocates on the stack is compiled once, fully but without the profile of its
        // calls, and the loop then kept its locals on the stack and called the validity's read at every step, 0.20 ns a row
        // of sixteen values with nulls at 128 bits where it takes 0.12.
        Span<byte> padded = stackalloc byte[LookedAnswers];
        if (answers.Length > FewAnswers && !answers.Contains(Trilean.Unknown))
        {
            BitTables(answers, padded);
            Tables128 bits = new Tables128(padded, 4);
            return answers.Length <= 128
                ? LookedRows128<T, OneOfBits, TValid>(answers, in bits, codes, limit, validity, validityOffset, destination, out bad)
                : LookedRows128<T, TwoOfBits, TValid>(answers, in bits, codes, limit, validity, validityOffset, destination, out bad);
        }

        int count = (int)BitOperations.RoundUpToPowerOf2((uint)(answers.Length + 15) >> 4);
        padded[answers.Length..(count * 16)].Clear();
        answers.CopyTo(padded);
        Tables128 tables = new Tables128(padded, count);
        return answers.Length switch
        {
            <= 16 => LookedRows128<T, One, TValid>(answers, in tables, codes, limit, validity, validityOffset, destination, out bad),
            <= 32 => LookedRows128<T, Two, TValid>(answers, in tables, codes, limit, validity, validityOffset, destination, out bad),
            <= 64 => LookedRows128<T, Four, TValid>(answers, in tables, codes, limit, validity, validityOffset, destination, out bad),
            <= 128 => LookedRows128<T, Eight, TValid>(answers, in tables, codes, limit, validity, validityOffset, destination, out bad),
            _ => LookedRows128<T, Sixteen, TValid>(answers, in tables, codes, limit, validity, validityOffset, destination, out bad),
        };
    }

    private static int LookedRows128<T, TTables, TValid>(
        ReadOnlySpan<byte> answers, in Tables128 tables, ReadOnlySpan<T> codes, ulong limit,
        ReadOnlySpan<byte> validity, int validityOffset, Span<byte> destination, out int bad)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        where TTables : struct, ITables
        where TValid : struct, IValidity
    {
        Vector128<T> top = Vector128.Create(T.CreateTruncating(limit - 1));
        Vector128<byte> unknown = Vector128.Create(Trilean.Unknown);
        Vector128<byte> nibble = Vector128.Create((byte)0x0F);
        ref T code0 = ref MemoryMarshal.GetReference(codes);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int rows = destination.Length;
        int row = 0;
        bad = -1;
        for (; row <= rows - 16; row += 16)
        {
            ulong valid = TValid.All ? ulong.MaxValue : BitWords.Load(validity, validityOffset + row);
            Vector128<byte> nulls = TValid.All ? Vector128<byte>.Zero : WordBytes.Clear128((ushort)valid);
            Vector128<byte> index = Narrowed128<T, TValid>(ref Unsafe.Add(ref code0, row), top, valid, nulls, out bool past);
            if (past)
            {
                bad = Rows(answers, codes, limit, validity, validityOffset, TValid.All, destination, row, row + 16);
                return row;
            }

            Vector128<byte> verdicts = TTables.Look128(in tables, index & nibble, index);
            if (!TValid.All)
            {
                verdicts = Vector128.ConditionalSelect(nulls, unknown, verdicts);
            }

            verdicts.StoreUnsafe(ref into, (nuint)row);
        }

        return row;
    }

    /// <summary>
    /// Thirty-two codes at <paramref name="at"/> as bytes, their low bits; <paramref name="past"/> whether a valid one, by
    /// the bits of <paramref name="valid"/>, is above the last code in range, <paramref name="top"/> in every lane. A byte's code reads its rows'
    /// validity from <paramref name="validBytes"/>, which the caller selects the verdicts by too.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Narrowed256<T, TValid>(ref T at, Vector256<T> top, ulong valid, Vector256<byte> validBytes, out bool past)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        where TValid : struct, IValidity
    {
        int count = Vector256<T>.Count;
        Vector256<T> a = Vector256.LoadUnsafe(ref at);
        if (Unsafe.SizeOf<T>() == 1)
        {
            past = (Vector256.GreaterThan(a, top) & validBytes.As<byte, T>()) != Vector256<T>.Zero;
            return a.As<T, byte>();
        }

        Vector256<T> above = Vector256.GreaterThan(a, top) & Valid256<T, TValid>(valid, 0);

        Vector256<T> b = Vector256.LoadUnsafe(ref at, (nuint)count);
        above |= Vector256.GreaterThan(b, top) & Valid256<T, TValid>(valid, count);
        if (Unsafe.SizeOf<T>() == 2)
        {
            past = above != Vector256<T>.Zero;
            return Vector256.Narrow(a.As<T, ushort>(), b.As<T, ushort>());
        }

        Vector256<T> c = Vector256.LoadUnsafe(ref at, (nuint)(2 * count));
        Vector256<T> d = Vector256.LoadUnsafe(ref at, (nuint)(3 * count));
        above |= (Vector256.GreaterThan(c, top) & Valid256<T, TValid>(valid, (2 * count)))
            | (Vector256.GreaterThan(d, top) & Valid256<T, TValid>(valid, (3 * count)));
        if (Unsafe.SizeOf<T>() == 4)
        {
            past = above != Vector256<T>.Zero;
            return Vector256.Narrow(
                Vector256.Narrow(a.As<T, uint>(), b.As<T, uint>()),
                Vector256.Narrow(c.As<T, uint>(), d.As<T, uint>()));
        }

        Vector256<T> e = Vector256.LoadUnsafe(ref at, (nuint)(4 * count));
        Vector256<T> f = Vector256.LoadUnsafe(ref at, (nuint)(5 * count));
        Vector256<T> g = Vector256.LoadUnsafe(ref at, (nuint)(6 * count));
        Vector256<T> h = Vector256.LoadUnsafe(ref at, (nuint)(7 * count));
        above |= (Vector256.GreaterThan(e, top) & Valid256<T, TValid>(valid, (4 * count)))
            | (Vector256.GreaterThan(f, top) & Valid256<T, TValid>(valid, (5 * count)))
            | (Vector256.GreaterThan(g, top) & Valid256<T, TValid>(valid, (6 * count)))
            | (Vector256.GreaterThan(h, top) & Valid256<T, TValid>(valid, (7 * count)));
        past = above != Vector256<T>.Zero;
        return Vector256.Narrow(
            Vector256.Narrow(
                Vector256.Narrow(a.As<T, ulong>(), b.As<T, ulong>()),
                Vector256.Narrow(c.As<T, ulong>(), d.As<T, ulong>())),
            Vector256.Narrow(
                Vector256.Narrow(e.As<T, ulong>(), f.As<T, ulong>()),
                Vector256.Narrow(g.As<T, ulong>(), h.As<T, ulong>())));
    }

    /// <summary>The lanes of the rows valid from bit <paramref name="shift"/> of <paramref name="valid"/>: all of them when every row is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<T> Valid256<T, TValid>(ulong valid, int shift)
        where TValid : struct, IValidity =>
        TValid.All ? Vector256<T>.AllBitsSet : WordBytes.Lanes256<T>(valid >> shift);

    /// <summary><see cref="Valid256"/> at 128 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> Valid128<T, TValid>(ulong valid, int shift)
        where TValid : struct, IValidity =>
        TValid.All ? Vector128<T>.AllBitsSet : WordBytes.Lanes128<T>(valid >> shift);

    /// <summary><see cref="Narrowed256"/> for sixteen codes at 128 bits, <paramref name="nulls"/> the null rows' bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Narrowed128<T, TValid>(ref T at, Vector128<T> top, ulong valid, Vector128<byte> nulls, out bool past)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        where TValid : struct, IValidity
    {
        int count = Vector128<T>.Count;
        Vector128<T> a = Vector128.LoadUnsafe(ref at);
        if (Unsafe.SizeOf<T>() == 1)
        {
            past = Vector128.AndNot(Vector128.GreaterThan(a, top), nulls.As<byte, T>()) != Vector128<T>.Zero;
            return a.As<T, byte>();
        }

        Vector128<T> above = Vector128.GreaterThan(a, top) & Valid128<T, TValid>(valid, 0);

        Vector128<T> b = Vector128.LoadUnsafe(ref at, (nuint)count);
        above |= Vector128.GreaterThan(b, top) & Valid128<T, TValid>(valid, count);
        if (Unsafe.SizeOf<T>() == 2)
        {
            past = above != Vector128<T>.Zero;
            return Vector128.Narrow(a.As<T, ushort>(), b.As<T, ushort>());
        }

        Vector128<T> c = Vector128.LoadUnsafe(ref at, (nuint)(2 * count));
        Vector128<T> d = Vector128.LoadUnsafe(ref at, (nuint)(3 * count));
        above |= (Vector128.GreaterThan(c, top) & Valid128<T, TValid>(valid, (2 * count)))
            | (Vector128.GreaterThan(d, top) & Valid128<T, TValid>(valid, (3 * count)));
        if (Unsafe.SizeOf<T>() == 4)
        {
            past = above != Vector128<T>.Zero;
            return Vector128.Narrow(
                Vector128.Narrow(a.As<T, uint>(), b.As<T, uint>()),
                Vector128.Narrow(c.As<T, uint>(), d.As<T, uint>()));
        }

        Vector128<T> e = Vector128.LoadUnsafe(ref at, (nuint)(4 * count));
        Vector128<T> f = Vector128.LoadUnsafe(ref at, (nuint)(5 * count));
        Vector128<T> g = Vector128.LoadUnsafe(ref at, (nuint)(6 * count));
        Vector128<T> h = Vector128.LoadUnsafe(ref at, (nuint)(7 * count));
        above |= (Vector128.GreaterThan(e, top) & Valid128<T, TValid>(valid, (4 * count)))
            | (Vector128.GreaterThan(f, top) & Valid128<T, TValid>(valid, (5 * count)))
            | (Vector128.GreaterThan(g, top) & Valid128<T, TValid>(valid, (6 * count)))
            | (Vector128.GreaterThan(h, top) & Valid128<T, TValid>(valid, (7 * count)));
        past = above != Vector128<T>.Zero;
        return Vector128.Narrow(
            Vector128.Narrow(
                Vector128.Narrow(a.As<T, ulong>(), b.As<T, ulong>()),
                Vector128.Narrow(c.As<T, ulong>(), d.As<T, ulong>())),
            Vector128.Narrow(
                Vector128.Narrow(e.As<T, ulong>(), f.As<T, ulong>()),
                Vector128.Narrow(g.As<T, ulong>(), h.As<T, ulong>())));
    }

    /// <summary>
    /// The answers as tables of sixteen, each in both 128-bit halves of a 256-bit vector, since <c>vpshufb</c> looks up
    /// within each half.
    /// </summary>
    private readonly struct Tables256
    {
        internal readonly Vector256<byte> T0, T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15;

        internal Tables256(ReadOnlySpan<byte> padded, int count)
        {
            T0 = Twice(padded, 0);
            T1 = count > 1 ? Twice(padded, 1) : default;
            T2 = count > 2 ? Twice(padded, 2) : default;
            T3 = count > 2 ? Twice(padded, 3) : default;
            T4 = count > 4 ? Twice(padded, 4) : default;
            T5 = count > 4 ? Twice(padded, 5) : default;
            T6 = count > 4 ? Twice(padded, 6) : default;
            T7 = count > 4 ? Twice(padded, 7) : default;
            T8 = count > 8 ? Twice(padded, 8) : default;
            T9 = count > 8 ? Twice(padded, 9) : default;
            T10 = count > 8 ? Twice(padded, 10) : default;
            T11 = count > 8 ? Twice(padded, 11) : default;
            T12 = count > 8 ? Twice(padded, 12) : default;
            T13 = count > 8 ? Twice(padded, 13) : default;
            T14 = count > 8 ? Twice(padded, 14) : default;
            T15 = count > 8 ? Twice(padded, 15) : default;
        }

        private static Vector256<byte> Twice(ReadOnlySpan<byte> padded, int table)
        {
            Vector128<byte> half = Vector128.Create<byte>(padded.Slice(16 * table, 16));
            return Vector256.Create(half, half);
        }
    }

    /// <summary>The answers as tables of sixteen, a 128-bit vector each.</summary>
    private readonly struct Tables128
    {
        internal readonly Vector128<byte> T0, T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15;

        internal Tables128(ReadOnlySpan<byte> padded, int count)
        {
            T0 = Vector128.Create<byte>(padded[..16]);
            T1 = count > 1 ? Vector128.Create<byte>(padded.Slice(16, 16)) : default;
            T2 = count > 2 ? Vector128.Create<byte>(padded.Slice(32, 16)) : default;
            T3 = count > 2 ? Vector128.Create<byte>(padded.Slice(48, 16)) : default;
            T4 = count > 4 ? Vector128.Create<byte>(padded.Slice(64, 16)) : default;
            T5 = count > 4 ? Vector128.Create<byte>(padded.Slice(80, 16)) : default;
            T6 = count > 4 ? Vector128.Create<byte>(padded.Slice(96, 16)) : default;
            T7 = count > 4 ? Vector128.Create<byte>(padded.Slice(112, 16)) : default;
            T8 = count > 8 ? Vector128.Create<byte>(padded.Slice(128, 16)) : default;
            T9 = count > 8 ? Vector128.Create<byte>(padded.Slice(144, 16)) : default;
            T10 = count > 8 ? Vector128.Create<byte>(padded.Slice(160, 16)) : default;
            T11 = count > 8 ? Vector128.Create<byte>(padded.Slice(176, 16)) : default;
            T12 = count > 8 ? Vector128.Create<byte>(padded.Slice(192, 16)) : default;
            T13 = count > 8 ? Vector128.Create<byte>(padded.Slice(208, 16)) : default;
            T14 = count > 8 ? Vector128.Create<byte>(padded.Slice(224, 16)) : default;
            T15 = count > 8 ? Vector128.Create<byte>(padded.Slice(240, 16)) : default;
        }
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
    /// How many tables of sixteen a lookup takes, and the lookup: each table looked up by the low four bits of every byte,
    /// the results chosen between by bit 4 of the byte, then 5, 6 and 7 as the tables require.
    /// </summary>
    private interface ITables
    {
        /// <summary>The tables: 1, 2, 4, 8 or 16.</summary>
        static abstract int Count { get; }

        /// <summary>Thirty-two answers, a byte's low bits in <paramref name="within"/> and its higher ones in <paramref name="index"/>.</summary>
        static abstract Vector256<byte> Look256(in Tables256 tables, Vector256<byte> within, Vector256<byte> index);

        /// <summary>Sixteen answers at 128 bits.</summary>
        static abstract Vector128<byte> Look128(in Tables128 tables, Vector128<byte> within, Vector128<byte> index);
    }

    private readonly struct One : ITables
    {
        public static int Count => 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<byte> Look256(in Tables256 t, Vector256<byte> within, Vector256<byte> index) => Avx2.Shuffle(t.T0, within);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Look128(in Tables128 t, Vector128<byte> within, Vector128<byte> index) => Lookup(t.T0, within);
    }

    private readonly struct Two : ITables
    {
        public static int Count => 2;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<byte> Look256(in Tables256 t, Vector256<byte> within, Vector256<byte> index) =>
            Avx2.BlendVariable(Avx2.Shuffle(t.T0, within), Avx2.Shuffle(t.T1, within), Top(index, 3));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Look128(in Tables128 t, Vector128<byte> within, Vector128<byte> index) =>
            Vector128.ConditionalSelect(Bit(index, 0x10), Lookup(t.T1, within), Lookup(t.T0, within));
    }

    private readonly struct Four : ITables
    {
        public static int Count => 4;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<byte> Look256(in Tables256 t, Vector256<byte> within, Vector256<byte> index)
        {
            Vector256<byte> four = Top(index, 3);
            return Avx2.BlendVariable(
                Avx2.BlendVariable(Avx2.Shuffle(t.T0, within), Avx2.Shuffle(t.T1, within), four),
                Avx2.BlendVariable(Avx2.Shuffle(t.T2, within), Avx2.Shuffle(t.T3, within), four),
                Top(index, 2));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Look128(in Tables128 t, Vector128<byte> within, Vector128<byte> index)
        {
            Vector128<byte> four = Bit(index, 0x10);
            return Vector128.ConditionalSelect(
                Bit(index, 0x20),
                Vector128.ConditionalSelect(four, Lookup(t.T3, within), Lookup(t.T2, within)),
                Vector128.ConditionalSelect(four, Lookup(t.T1, within), Lookup(t.T0, within)));
        }
    }

    private readonly struct Eight : ITables
    {
        public static int Count => 8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<byte> Look256(in Tables256 t, Vector256<byte> within, Vector256<byte> index)
        {
            Vector256<byte> four = Top(index, 3);
            Vector256<byte> five = Top(index, 2);
            Vector256<byte> low = Avx2.BlendVariable(
                Avx2.BlendVariable(Avx2.Shuffle(t.T0, within), Avx2.Shuffle(t.T1, within), four),
                Avx2.BlendVariable(Avx2.Shuffle(t.T2, within), Avx2.Shuffle(t.T3, within), four),
                five);
            Vector256<byte> high = Avx2.BlendVariable(
                Avx2.BlendVariable(Avx2.Shuffle(t.T4, within), Avx2.Shuffle(t.T5, within), four),
                Avx2.BlendVariable(Avx2.Shuffle(t.T6, within), Avx2.Shuffle(t.T7, within), four),
                five);
            return Avx2.BlendVariable(low, high, Top(index, 1));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Look128(in Tables128 t, Vector128<byte> within, Vector128<byte> index)
        {
            Vector128<byte> four = Bit(index, 0x10);
            Vector128<byte> five = Bit(index, 0x20);
            Vector128<byte> low = Vector128.ConditionalSelect(
                five,
                Vector128.ConditionalSelect(four, Lookup(t.T3, within), Lookup(t.T2, within)),
                Vector128.ConditionalSelect(four, Lookup(t.T1, within), Lookup(t.T0, within)));
            Vector128<byte> high = Vector128.ConditionalSelect(
                five,
                Vector128.ConditionalSelect(four, Lookup(t.T7, within), Lookup(t.T6, within)),
                Vector128.ConditionalSelect(four, Lookup(t.T5, within), Lookup(t.T4, within)));
            return Vector128.ConditionalSelect(Bit(index, 0x40), high, low);
        }
    }

    private readonly struct Sixteen : ITables
    {
        public static int Count => 16;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<byte> Look256(in Tables256 t, Vector256<byte> within, Vector256<byte> index)
        {
            Vector256<byte> four = Top(index, 3);
            Vector256<byte> five = Top(index, 2);
            Vector256<byte> six = Top(index, 1);
            Vector256<byte> a = Avx2.BlendVariable(
                Avx2.BlendVariable(
                    Avx2.BlendVariable(Avx2.Shuffle(t.T0, within), Avx2.Shuffle(t.T1, within), four),
                    Avx2.BlendVariable(Avx2.Shuffle(t.T2, within), Avx2.Shuffle(t.T3, within), four),
                    five),
                Avx2.BlendVariable(
                    Avx2.BlendVariable(Avx2.Shuffle(t.T4, within), Avx2.Shuffle(t.T5, within), four),
                    Avx2.BlendVariable(Avx2.Shuffle(t.T6, within), Avx2.Shuffle(t.T7, within), four),
                    five),
                six);
            Vector256<byte> b = Avx2.BlendVariable(
                Avx2.BlendVariable(
                    Avx2.BlendVariable(Avx2.Shuffle(t.T8, within), Avx2.Shuffle(t.T9, within), four),
                    Avx2.BlendVariable(Avx2.Shuffle(t.T10, within), Avx2.Shuffle(t.T11, within), four),
                    five),
                Avx2.BlendVariable(
                    Avx2.BlendVariable(Avx2.Shuffle(t.T12, within), Avx2.Shuffle(t.T13, within), four),
                    Avx2.BlendVariable(Avx2.Shuffle(t.T14, within), Avx2.Shuffle(t.T15, within), four),
                    five),
                six);

            // Bit 7 is the byte's own top bit, which the blend reads.
            return Avx2.BlendVariable(a, b, index);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Look128(in Tables128 t, Vector128<byte> within, Vector128<byte> index)
        {
            Vector128<byte> four = Bit(index, 0x10);
            Vector128<byte> five = Bit(index, 0x20);
            Vector128<byte> six = Bit(index, 0x40);
            Vector128<byte> a = Vector128.ConditionalSelect(
                six,
                Vector128.ConditionalSelect(
                    five,
                    Vector128.ConditionalSelect(four, Lookup(t.T7, within), Lookup(t.T6, within)),
                    Vector128.ConditionalSelect(four, Lookup(t.T5, within), Lookup(t.T4, within))),
                Vector128.ConditionalSelect(
                    five,
                    Vector128.ConditionalSelect(four, Lookup(t.T3, within), Lookup(t.T2, within)),
                    Vector128.ConditionalSelect(four, Lookup(t.T1, within), Lookup(t.T0, within))));
            Vector128<byte> b = Vector128.ConditionalSelect(
                six,
                Vector128.ConditionalSelect(
                    five,
                    Vector128.ConditionalSelect(four, Lookup(t.T15, within), Lookup(t.T14, within)),
                    Vector128.ConditionalSelect(four, Lookup(t.T13, within), Lookup(t.T12, within))),
                Vector128.ConditionalSelect(
                    five,
                    Vector128.ConditionalSelect(four, Lookup(t.T11, within), Lookup(t.T10, within)),
                    Vector128.ConditionalSelect(four, Lookup(t.T9, within), Lookup(t.T8, within))));
            return Vector128.ConditionalSelect(Bit(index, 0x80), b, a);
        }
    }

    /// <summary>
    /// Up to 128 answers of a bit each: the byte that bits 3 to 6 of the code name, and in it the bit that bits 0 to 2 name,
    /// its answer 1 or 0 as <see cref="Trilean.True"/> and <see cref="Trilean.False"/> are.
    /// </summary>
    private readonly struct OneOfBits : ITables
    {
        public static int Count => 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<byte> Look256(in Tables256 t, Vector256<byte> within, Vector256<byte> index) =>
            Vector256.Min(
                Avx2.Shuffle(t.T0, Eighth(index)) & Avx2.Shuffle(t.T2, index & Vector256.Create((byte)7)), Vector256<byte>.One);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Look128(in Tables128 t, Vector128<byte> within, Vector128<byte> index) =>
            Vector128.Min(
                Lookup(t.T0, Eighth(index)) & Lookup(t.T2, index & Vector128.Create((byte)7)), Vector128<byte>.One);
    }

    /// <summary>Up to 256 answers of a bit each, as <see cref="OneOfBits"/>, bit 7 of the code choosing between two tables.</summary>
    private readonly struct TwoOfBits : ITables
    {
        public static int Count => 2;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<byte> Look256(in Tables256 t, Vector256<byte> within, Vector256<byte> index)
        {
            // Bit 7 is the byte's own top bit, which the blend reads.
            Vector256<byte> eighth = Eighth(index);
            Vector256<byte> eight = Avx2.BlendVariable(Avx2.Shuffle(t.T0, eighth), Avx2.Shuffle(t.T1, eighth), index);
            return Vector256.Min(eight & Avx2.Shuffle(t.T2, index & Vector256.Create((byte)7)), Vector256<byte>.One);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Look128(in Tables128 t, Vector128<byte> within, Vector128<byte> index)
        {
            Vector128<byte> eighth = Eighth(index);
            Vector128<byte> eight = Vector128.ConditionalSelect(Bit(index, 0x80), Lookup(t.T1, eighth), Lookup(t.T0, eighth));
            return Vector128.Min(eight & Lookup(t.T2, index & Vector128.Create((byte)7)), Vector128<byte>.One);
        }
    }

    /// <summary>Bits 3 to 6 of every byte, those a shift of 16 bits carries in from the byte above cleared.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Eighth(Vector256<byte> index) =>
        Vector256.ShiftRightLogical(index.AsUInt16(), 3).AsByte() & Vector256.Create((byte)0x0F);

    /// <summary><see cref="Eighth(Vector256{byte})"/> at 128 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Eighth(Vector128<byte> index) =>
        Vector128.ShiftRightLogical(index.AsUInt16(), 3).AsByte() & Vector128.Create((byte)0x0F);

    /// <summary>
    /// Every byte of <paramref name="index"/> shifted left by <paramref name="shift"/>, so that bit 7 − shift reaches the
    /// byte's top bit, which a blend reads: the bits a 16-bit shift carries in from the byte below never reach it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Top(Vector256<byte> index, [ConstantExpected(Min = 1, Max = 3)] byte shift) =>
        Avx2.ShiftLeftLogical(index.AsUInt16(), shift).AsByte();

    /// <summary>All ones in each byte of <paramref name="index"/> where the bits of <paramref name="mask"/> are set, a select mask.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Bit(Vector128<byte> index, byte mask) =>
        Vector128.Equals(index & Vector128.Create(mask), Vector128.Create(mask));

    /// <summary>Sixteen bytes of <paramref name="table"/> by indices of four bits: <c>pshufb</c> on x64, <c>tbl</c> on ARM64.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Lookup(Vector128<byte> table, Vector128<byte> within) =>
        Ssse3.IsSupported ? Ssse3.Shuffle(table, within) : AdvSimd.Arm64.VectorTableLookup(table, within);

    /// <summary>The most answers <see cref="Gathered"/> copies to the stack to gather from: 4 KiB.</summary>
    private const int GatheredAnswers = 4_096;

    /// <summary>
    /// The rows of a dictionary of at most <see cref="GatheredAnswers"/> values coded in 32 bits or fewer, past what the
    /// tables look up, with nulls: sixteen rows two gathers of eight on AVX2, each code held to the table, its answer
    /// gathered as the low byte of four read from it (the answers copied to the stack with room past the last), the nulls
    /// made unknown from their bits.
    /// </summary>
    /// <remarks>
    /// Only with nulls: 65,536 rows into 300 or 4,000 answers, one row in eight null, took 0.43 ns a row gathered and 0.78
    /// a row by <see cref="Clamped"/>; every row valid, 0.34 to 0.36 gathered and 0.28 by <see cref="Dense"/> (Zen 4).
    /// </remarks>
    /// <returns>
    /// The rows answered, a multiple of sixteen: the block where a valid row's code is at or past
    /// <paramref name="limit"/> is left to the scalar loops, which report it.
    /// </returns>
    [SkipLocalsInit]
    private static unsafe int Gathered<T>(
        ReadOnlySpan<byte> answers, ReadOnlySpan<T> codes, uint limit,
        ReadOnlySpan<byte> validity, int validityOffset, bool allValid, Span<byte> destination)
        where T : unmanaged
    {
        // The bytes past the last answer are read by the gathers of the last codes and dropped: cleared all the same, so that
        // nothing of the stack reaches a verdict even then.
        Span<byte> padded = stackalloc byte[answers.Length + sizeof(int)];
        answers.CopyTo(padded);
        padded[answers.Length..].Clear();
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
    /// The rows of a dictionary of at most <see cref="PermutedBits"/> values coded in 32 bits or fewer, 64 rows a step: the
    /// answers a bit each in two registers or four, whose byte the codes past their low three bits look up by <c>vpermi2b</c>,
    /// and whose bit those three bits choose; the unknown ones in as many registers of their own, when there are any.
    /// </summary>
    /// <returns>
    /// The rows answered, a multiple of 64; <paramref name="bad"/> the first valid row whose code is at or past
    /// <paramref name="limit"/>, or -1. A null row's code may be anything: its lookup is thrown away.
    /// </returns>
    private static int Bits512<T, TValid>(
        ReadOnlySpan<byte> answers, ReadOnlySpan<T> codes, ulong limit,
        ReadOnlySpan<byte> validity, int validityOffset, Span<byte> destination, out int bad)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        where TValid : struct, IValidity
    {
        Span<ulong> table = stackalloc ulong[PermutedBits / 64];
        table.Clear();
        Trilean.ToWords(answers, Trilean.True, equal: true, table);
        Vector512<byte> t0 = Vector512.Create<ulong>(table[..8]).AsByte();
        Vector512<byte> t1 = Vector512.Create<ulong>(table[8..16]).AsByte();
        Vector512<byte> t2 = Vector512.Create<ulong>(table[16..24]).AsByte();
        Vector512<byte> t3 = Vector512.Create<ulong>(table[24..]).AsByte();
        bool four = answers.Length > PermutedBits / 2;
        table.Clear();
        bool some = Trilean.ToWords(answers, Trilean.Unknown, equal: true, table) > 0;
        Vector512<byte> u0 = Vector512.Create<ulong>(table[..8]).AsByte();
        Vector512<byte> u1 = Vector512.Create<ulong>(table[8..16]).AsByte();
        Vector512<byte> u2 = Vector512.Create<ulong>(table[16..24]).AsByte();
        Vector512<byte> u3 = Vector512.Create<ulong>(table[24..]).AsByte();

        Vector512<T> last = Vector512.Create(T.CreateTruncating(limit - 1));
        WordBytes spread = WordBytes.Create();
        Vector512<byte> unknown = Vector512.Create(Trilean.Unknown);
        Vector512<byte> bitOf = Vector512.Create(BitOfThree).AsByte();
        Vector512<byte> three = Vector512.Create((byte)7);
        ref T from = ref MemoryMarshal.GetReference(codes);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        int rows = destination.Length;
        int row = 0;
        bad = -1;
        for (; row <= rows - 64; row += 64)
        {
            ulong valid = TValid.All ? ulong.MaxValue : BitWords.Load(validity, validityOffset + row);
            Vector512<byte> index = Eighths<T, TValid>(ref Unsafe.Add(ref from, row), spread, valid, out Vector512<byte> eighth, out Vector512<T> greatest);
            if (Vector512.GreaterThanAny(greatest, last))
            {
                // A valid row's code names no value: the block row by row, which finds it.
                bad = Rows(answers, codes, limit, validity, validityOffset, TValid.All, destination, row, row + 64);
                return row;
            }

            Vector512<byte> bit = Avx512BW.Shuffle(bitOf, index & three);
            Vector512<byte> verdicts = BitOf(t0, t1, t2, t3, eighth, bit, four);
            if (some)
            {
                // A state of 2 where the unknown answers' bit is set, the true ones' being clear there.
                Vector512<byte> none = BitOf(u0, u1, u2, u3, eighth, bit, four);
                verdicts |= none + none;
            }

            if (!TValid.All)
            {
                verdicts = Vector512.ConditionalSelect(spread.Clear(valid), unknown, verdicts);
            }

            verdicts.StoreUnsafe(ref into, (nuint)row);
        }

        return row;
    }

    /// <summary>
    /// One where the bit <paramref name="bit"/> is set of the byte <paramref name="eighth"/> names among 128 in two registers,
    /// or 256 in four; zero elsewhere.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> BitOf(
        Vector512<byte> t0, Vector512<byte> t1, Vector512<byte> t2, Vector512<byte> t3, Vector512<byte> eighth, Vector512<byte> bit, bool four)
    {
        Vector512<byte> eight = Avx512Vbmi.PermuteVar64x8x2(t0, eighth, t1);
        if (four)
        {
            // The top bit of the byte's number, the code's bit 10, chooses between the pairs.
            eight = Vector512.ConditionalSelect(
                Vector512.LessThan(eighth.AsSByte(), Vector512<sbyte>.Zero).AsByte(), Avx512Vbmi.PermuteVar64x8x2(t2, eighth, t3), eight);
        }

        return Vector512.Min(eight & bit, Vector512<byte>.One);
    }

    /// <summary>
    /// <see cref="Narrowed"/>, and the same codes past their low three bits as bytes in <paramref name="eighth"/>: for codes
    /// of 32 bits or fewer, those of the valid rows below 2,048.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Eighths<T, TValid>(
        ref T at, in WordBytes spread, ulong valid, out Vector512<byte> eighth, out Vector512<T> greatest)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        where TValid : struct, IValidity
    {
        if (typeof(T) == typeof(byte))
        {
            Vector512<byte> bytes = Narrowed<T, TValid>(ref at, spread, valid, out greatest);
            eighth = Vector512.ShiftRightLogical(bytes.AsUInt16(), 3).AsByte() & Vector512.Create((byte)0x1F);
            return bytes;
        }

        Vector512<ushort> low;
        Vector512<ushort> high;
        if (typeof(T) == typeof(ushort))
        {
            ref ushort first = ref Unsafe.As<T, ushort>(ref at);
            low = Vector512.LoadUnsafe(ref first);
            high = Vector512.LoadUnsafe(ref first, 32);
            greatest = (TValid.All
                ? Vector512.Max(low, high)
                : Vector512.Max(low & spread.Lanes<ushort>(valid, 0), high & spread.Lanes<ushort>(valid, 1))).As<ushort, T>();
        }
        else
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
            low = Vector512.Narrow(a, b);
            high = Vector512.Narrow(c, d);
        }

        eighth = Vector512.Narrow(Vector512.ShiftRightLogical(low, 3), Vector512.ShiftRightLogical(high, 3));
        return Vector512.Narrow(low, high);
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
