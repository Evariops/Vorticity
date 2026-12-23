using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Types;

namespace Vorticity.Arrays.Decoders.Compressed;

/// <summary>
/// Typed row movement: gather, tile and masked gather, with the physical-type dispatch done once
/// per call instead of once per row. Several encodings move canonical rows around rather than
/// compute them, and in such a loop the dispatch is the body, so each kernel switches on the code
/// type once and on the value width once, then calls a loop generic in both that the runtime
/// specializes into a plain load and store.
/// </summary>
/// <remarks>
/// Value widths are 1, 2, 4 and 8 for primitives and decimals, 16 for a view or a 128-bit decimal,
/// and 32 for a 256-bit one. <c>Vector128&lt;byte&gt;</c> stands in for the 16-byte unit because it
/// is a real unmanaged type whose assignment already compiles to one pair of instructions, and,
/// being a type rather than an intrinsic call, it stays correct when hardware intrinsics are
/// disabled. Every code is range-checked against the value count before it indexes anything: a
/// dictionary's claim that all its values are referenced is a hint, and must never let that check
/// be skipped.
/// </remarks>
internal static class RowKernels
{
    /// <summary>Value widths this file has a typed kernel for.</summary>
    /// <param name="width">Bytes per row.</param>
    internal static bool HasTypedWidth(int width) => width is 1 or 2 or 4 or 8 or 16 or 32;

    /// <summary>
    /// Fills <paramref name="destination"/> with repeats of <paramref name="element"/>.
    /// </summary>
    /// <param name="destination">A whole number of elements.</param>
    /// <param name="element">One element; its length is the stride.</param>
    /// <remarks>
    /// The widths that fit a primitive go through <c>Span&lt;T&gt;.Fill</c>, which is the vectorized
    /// memset. The rest double: write one element, then copy what is written over what is not, so
    /// filling costs a logarithmic number of block copies rather than one copy per element.
    /// </remarks>
    internal static void Tile(Span<byte> destination, ReadOnlySpan<byte> element)
    {
        int width = element.Length;
        if (width == 0 || destination.IsEmpty)
        {
            return;
        }

        switch (width)
        {
            case 1:
                destination.Fill(element[0]);
                return;
            case 2:
                MemoryMarshal.Cast<byte, ushort>(destination)
                    .Fill(MemoryMarshal.Read<ushort>(element));
                return;
            case 4:
                MemoryMarshal.Cast<byte, uint>(destination)
                    .Fill(MemoryMarshal.Read<uint>(element));
                return;
            case 8:
                MemoryMarshal.Cast<byte, ulong>(destination)
                    .Fill(MemoryMarshal.Read<ulong>(element));
                return;
            default:
                break;
        }

        element.CopyTo(destination);
        int filled = width;
        while (filled < destination.Length)
        {
            int chunk = Math.Min(filled, destination.Length - filled);
            destination[..chunk].CopyTo(destination.Slice(filled, chunk));
            filled += chunk;
        }
    }

    /// <summary>
    /// Writes <paramref name="count"/> copies of row <paramref name="sourceRow"/> at row
    /// <paramref name="destinationRow"/>.
    /// </summary>
    /// <param name="width">Bytes per row.</param>
    /// <param name="source">The source rows.</param>
    /// <param name="sourceRow">The row to repeat, already bounds-checked.</param>
    /// <param name="destination">The destination rows.</param>
    /// <param name="destinationRow">First destination row.</param>
    /// <param name="count">How many rows.</param>
    internal static void TileRow(
        int width, ReadOnlySpan<byte> source, int sourceRow,
        Span<byte> destination, int destinationRow, int count) =>
        Tile(
            destination.Slice(destinationRow * width, count * width),
            source.Slice(sourceRow * width, width));

    /// <summary>
    /// Gathers <paramref name="count"/> rows of <paramref name="values"/> through
    /// <paramref name="codes"/>, checking every code against <paramref name="valuesLength"/>.
    /// </summary>
    /// <param name="codes">The codes, as their own physical type.</param>
    /// <param name="codesPType">The codes' physical type; must be an integer.</param>
    /// <param name="values">The value rows.</param>
    /// <param name="width">Bytes per value row.</param>
    /// <param name="valuesLength">Rows in <paramref name="values"/>.</param>
    /// <param name="destination">Exactly <paramref name="count"/> rows of room.</param>
    /// <param name="count">Rows to gather.</param>
    /// <returns>
    /// The row of the first out-of-range code, or -1 when every code was in range. The caller
    /// raises, because only it knows the encoding's name and the code's value.
    /// </returns>
    internal static int Gather(
        ReadOnlySpan<byte> codes, PType codesPType, ReadOnlySpan<byte> values, int width,
        int valuesLength, Span<byte> destination, int count) => codesPType switch
        {
            PType.U8 => GatherCodes<byte>(codes, values, width, valuesLength, destination, count),
            PType.U16 => GatherCodes<ushort>(codes, values, width, valuesLength, destination, count),
            PType.U32 => GatherCodes<uint>(codes, values, width, valuesLength, destination, count),
            PType.U64 => GatherCodes<ulong>(codes, values, width, valuesLength, destination, count),
            PType.I8 => GatherCodes<sbyte>(codes, values, width, valuesLength, destination, count),
            PType.I16 => GatherCodes<short>(codes, values, width, valuesLength, destination, count),
            PType.I32 => GatherCodes<int>(codes, values, width, valuesLength, destination, count),
            _ => GatherCodes<long>(codes, values, width, valuesLength, destination, count),
        };

    /// <summary>
    /// Gathers rows whose code is non-null, clearing the rest, and writes the output validity.
    /// </summary>
    /// <param name="codes">The codes, as their own physical type.</param>
    /// <param name="codesPType">The codes' physical type.</param>
    /// <param name="values">The value rows.</param>
    /// <param name="width">Bytes per value row.</param>
    /// <param name="valuesLength">Rows in <paramref name="values"/>.</param>
    /// <param name="destination">Exactly <paramref name="count"/> rows of room.</param>
    /// <param name="count">Rows to produce.</param>
    /// <param name="codeBits">
    /// The codes' validity bitmap, or empty when every code is valid. A row whose bit is clear
    /// never reads its code -- upstream lets a null position carry any code at all, because the
    /// codes child may have been compressed further -- and its value bytes are zeroed rather than
    /// left as the allocator found them.
    /// </param>
    /// <param name="codeBitOffset">Bit position of row 0 in <paramref name="codeBits"/>.</param>
    /// <param name="valueBits">
    /// The values' validity bitmap, or empty when <paramref name="valuesAllValid"/> settles it.
    /// </param>
    /// <param name="valueBitOffset">Bit position of value 0 in <paramref name="valueBits"/>.</param>
    /// <param name="valuesAllValid">Whether every value row is valid.</param>
    /// <param name="outputBits">
    /// The output validity, starting all-clear; empty when the output tracks no validity.
    /// </param>
    /// <returns>The row of the first out-of-range code, or -1.</returns>
    internal static int GatherMasked(
        ReadOnlySpan<byte> codes, PType codesPType, ReadOnlySpan<byte> values, int width,
        int valuesLength, Span<byte> destination, int count,
        ReadOnlySpan<byte> codeBits, int codeBitOffset,
        ReadOnlySpan<byte> valueBits, int valueBitOffset, bool valuesAllValid,
        Span<byte> outputBits) => codesPType switch
        {
            PType.U8 => MaskedCodes<byte>(
                codes, values, width, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            PType.U16 => MaskedCodes<ushort>(
                codes, values, width, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            PType.U32 => MaskedCodes<uint>(
                codes, values, width, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            PType.U64 => MaskedCodes<ulong>(
                codes, values, width, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            PType.I8 => MaskedCodes<sbyte>(
                codes, values, width, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            PType.I16 => MaskedCodes<short>(
                codes, values, width, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            PType.I32 => MaskedCodes<int>(
                codes, values, width, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            _ => MaskedCodes<long>(
                codes, values, width, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
        };

    private static int MaskedCodes<TCode>(
        ReadOnlySpan<byte> codes, ReadOnlySpan<byte> values, int width, int valuesLength,
        Span<byte> destination, int count,
        ReadOnlySpan<byte> codeBits, int codeBitOffset,
        ReadOnlySpan<byte> valueBits, int valueBitOffset, bool valuesAllValid,
        Span<byte> outputBits)
        where TCode : unmanaged
    {
        ReadOnlySpan<TCode> typed = MemoryMarshal.Cast<byte, TCode>(codes)[..count];
        return width switch
        {
            1 => MaskedCore<TCode, byte>(
                typed, values, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            2 => MaskedCore<TCode, ushort>(
                typed, values, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            4 => MaskedCore<TCode, uint>(
                typed, values, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            8 => MaskedCore<TCode, ulong>(
                typed, values, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            16 => MaskedCore<TCode, Vector128<byte>>(
                typed, values, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            32 => MaskedCore<TCode, Block32>(
                typed, values, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
            _ => MaskedWide(
                typed, values, width, valuesLength, destination, count, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, outputBits),
        };
    }

    /// <summary>
    /// The nullable-values gather with the dictionary's validity already one byte per entry.
    /// </summary>
    /// <remarks>
    /// Every access is provable before the loop: <paramref name="codes"/> and
    /// <paramref name="target"/> are both exactly the row count, a code past
    /// <paramref name="limit"/> returns before it indexes anything, and
    /// <paramref name="flags"/> has one entry per value -- which is what
    /// <paramref name="limit"/> counts.
    /// </remarks>
    private static int MaskedExpanded<TCode, TValue>(
        ReadOnlySpan<TCode> codes, ReadOnlySpan<TValue> source, Span<TValue> target,
        ReadOnlySpan<byte> flags, uint limit, Span<byte> outputBits)
        where TCode : unmanaged
        where TValue : unmanaged
    {
        ref TCode codeRef = ref MemoryMarshal.GetReference(codes);
        ref TValue sourceRef = ref MemoryMarshal.GetReference(source);
        ref TValue targetRef = ref MemoryMarshal.GetReference(target);
        ref byte flagRef = ref MemoryMarshal.GetReference(flags);

        // Sixty-four rows at a time whose codes are all proven in range by one vector compare: they
        // are gathered with no test, and their validity is their values' flags. A word that holds a
        // code past the dictionary goes row by row below, which finds it.
        int words = target.Length & ~63;
        int start = 0;
        for (; start < words; start += 64)
        {
            ref TCode wordCodes = ref Unsafe.Add(ref codeRef, start);
            if (!AllBelow(ref wordCodes, 64, limit))
            {
                break;
            }

            ulong output = GatherInside<TCode, TValue, ValuesFlagged>(
                ref wordCodes, ref sourceRef, ref Unsafe.Add(ref targetRef, start), ref flagRef, 64);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(outputBits.Slice(start >> 3, 8), output);
        }

        // The gather and the mask stay in one body rather than becoming two passes: a second walk
        // over the codes costs more than the register pressure it relieves, and there is no
        // dependency between the value store and the mask arithmetic for a split to break.
        //
        // The full block is its own loop with a constant eight iterations, for the reason the
        // bitmap form below gives: a variable trip count costs the unroll, and with it the constant
        // shift amounts and the eight independent gathers in flight at once.
        int whole = target.Length & ~7;
        for (int block = start; block < whole; block += 8)
        {
            int mask = 0;
            for (int k = 0; k < 8; k++)
            {
                int row = block + k;
                uint code = WidenCode(Unsafe.Add(ref codeRef, row));
                if (code >= limit)
                {
                    return row;
                }

                Unsafe.Add(ref targetRef, row) = Unsafe.Add(ref sourceRef, (nint)code);
                mask |= Unsafe.Add(ref flagRef, (nint)code) << k;
            }

            outputBits[block >> 3] = (byte)mask;
        }

        if (whole < target.Length)
        {
            int mask = 0;
            for (int row = whole; row < target.Length; row++)
            {
                uint code = WidenCode(Unsafe.Add(ref codeRef, row));
                if (code >= limit)
                {
                    return row;
                }

                Unsafe.Add(ref targetRef, row) = Unsafe.Add(ref sourceRef, (nint)code);
                mask |= Unsafe.Add(ref flagRef, (nint)code) << (row - whole);
            }

            outputBits[whole >> 3] = (byte)mask;
        }

        return -1;
    }

    private static int MaskedCore<TCode, TValue>(
        ReadOnlySpan<TCode> codes, ReadOnlySpan<byte> values, int valuesLength,
        Span<byte> destination, int count,
        ReadOnlySpan<byte> codeBits, int codeBitOffset,
        ReadOnlySpan<byte> valueBits, int valueBitOffset, bool valuesAllValid,
        Span<byte> outputBits)
        where TCode : unmanaged
        where TValue : unmanaged
    {
        ReadOnlySpan<TValue> source = MemoryMarshal.Cast<byte, TValue>(values)[..valuesLength];
        Span<TValue> target = MemoryMarshal.Cast<byte, TValue>(destination)[..count];
        uint limit = (uint)valuesLength;
        bool codesAllValid = codeBits.IsEmpty;
        bool tracked = !outputBits.IsEmpty;

        // Every code valid, the values possibly not: a dictionary whose values are nullable. There
        // is no code mask to test, and the output validity is a bit per row written in order, so it
        // is accumulated a byte at a time and stored once instead of eight read-modify-writes of
        // the same byte.
        if (codesAllValid && tracked && !valuesAllValid)
        {
            // Four bounds checks per row become one for the whole loop. Every access inside the
            // block below is provable from a fact established before it, so the checks are not
            // removed on trust - they are removed because they are redundant:
            //
            //   * codes[row]        - `codes` is sliced to exactly the row count here;
            //   * source[code]      - `code >= limit` returns first, and source.Length == limit;
            //   * target[row]       - `target` is already sliced to the row count;
            //   * valueBits[bit>>3] - `bit < valueBitOffset + valuesLength`, and the guard below
            //                         checks the bitmap covers exactly that many bits.
            //
            // The guard failing is not an error: it falls through to the general loop, which
            // checks everything per row and reports a malformed file. That matters, because the
            // bitmap's extent comes from the file and this is a reader hostile input is aimed at:
            // the checks go away when they are provably redundant, not when they are merely
            // unlikely to fire.
            if (codes.Length >= target.Length
                && !valueBits.IsEmpty
                && (long)valueBits.Length * 8 >= (long)valueBitOffset + valuesLength)
            {
                ReadOnlySpan<TCode> rowCodes = codes[..target.Length];

                // One byte per dictionary entry, expanded once. The row body gathers twice from the
                // dictionary, the value and the value's validity bit, and extracting that bit from
                // a bitmap takes several operations where a table of bytes takes a load, a shift
                // and an or.
                //
                // The expansion costs one pass over the dictionary against one per row, so it is
                // taken only when the dictionary is the smaller of the two, which is the case
                // dictionary encoding is for. A dictionary larger than the column it encodes keeps
                // the bitmap form below, where the table would cost more cache than the bit
                // arithmetic it saves.
                if (valuesLength <= target.Length)
                {
                    Scratch<byte> flagScratch = new Scratch<byte>(valuesLength, default);
                    try
                    {
                        Span<byte> flags = flagScratch.Span;
                        for (int entry = 0; entry < valuesLength; entry++)
                        {
                            int at = valueBitOffset + entry;
                            flags[entry] = (byte)((valueBits[at >> 3] >> (at & 7)) & 1);
                        }

                        return MaskedExpanded(rowCodes, source, target, flags, limit, outputBits);
                    }
                    finally
                    {
                        flagScratch.Dispose();
                    }
                }

                ref TCode codeRef = ref MemoryMarshal.GetReference(rowCodes);
                ref TValue sourceRef = ref MemoryMarshal.GetReference(source);
                ref TValue targetRef = ref MemoryMarshal.GetReference(target);
                ref byte bitsRef = ref MemoryMarshal.GetReference(valueBits);

                // The full block is its own loop with a constant eight iterations. Sharing one loop
                // with the tail would make the trip count a variable, which costs the unroll, and
                // with it the constant shift amounts and the chance for eight independent gathers
                // to be in flight at once. Only the last block of a column is ever short.
                int whole = target.Length & ~7;
                for (int block = 0; block < whole; block += 8)
                {
                    int mask = 0;
                    for (int k = 0; k < 8; k++)
                    {
                        int row = block + k;
                        uint code = WidenCode(Unsafe.Add(ref codeRef, row));
                        if (code >= limit)
                        {
                            return row;
                        }

                        Unsafe.Add(ref targetRef, row) = Unsafe.Add(ref sourceRef, (nint)code);
                        int bit = valueBitOffset + (int)code;
                        mask |= ((Unsafe.Add(ref bitsRef, bit >> 3) >> (bit & 7)) & 1) << k;
                    }

                    outputBits[block >> 3] = (byte)mask;
                }

                if (whole < target.Length)
                {
                    int mask = 0;
                    for (int row = whole; row < target.Length; row++)
                    {
                        uint code = WidenCode(Unsafe.Add(ref codeRef, row));
                        if (code >= limit)
                        {
                            return row;
                        }

                        Unsafe.Add(ref targetRef, row) = Unsafe.Add(ref sourceRef, (nint)code);
                        int bit = valueBitOffset + (int)code;
                        mask |= ((Unsafe.Add(ref bitsRef, bit >> 3) >> (bit & 7)) & 1) << (row - whole);
                    }

                    outputBits[whole >> 3] = (byte)mask;
                }

                return -1;
            }

            for (int block = 0; block < target.Length; block += 8)
            {
                int rows = Math.Min(8, target.Length - block);
                int mask = 0;
                for (int k = 0; k < rows; k++)
                {
                    int row = block + k;
                    uint code = WidenCode(codes[row]);
                    if (code >= limit)
                    {
                        return row;
                    }

                    target[row] = source[(int)code];
                    int bit = valueBitOffset + (int)code;
                    mask |= ((valueBits[bit >> 3] >> (bit & 7)) & 1) << k;
                }

                outputBits[block >> 3] = (byte)mask;
            }

            return -1;
        }

        // Nullable codes: sixty-four rows of the codes' validity at a time, when every access can be
        // proven before the loop, as above.
        if (!codesAllValid
            && limit > 0
            && codes.Length >= target.Length
            && (long)codeBits.Length * 8 >= (long)codeBitOffset + target.Length
            && (!tracked || outputBits.Length >= (target.Length + 7) / 8)
            && (valuesAllValid || (!valueBits.IsEmpty && (long)valueBits.Length * 8 >= (long)valueBitOffset + valuesLength)))
        {
            return MaskedWords(
                codes[..target.Length], source, target, codeBits, codeBitOffset,
                valueBits, valueBitOffset, valuesAllValid, limit, tracked ? outputBits : default);
        }

        for (int row = 0; row < target.Length; row++)
        {
            if (!codesAllValid &&
                (codeBits[(codeBitOffset + row) >> 3] & (1 << ((codeBitOffset + row) & 7))) == 0)
            {
                target[row] = default;
                continue;
            }

            uint code = WidenCode(codes[row]);
            if (code >= limit)
            {
                return row;
            }

            target[row] = source[(int)code];
            if (!tracked)
            {
                continue;
            }

            int bit = valueBitOffset + (int)code;
            if (valuesAllValid ||
                (!valueBits.IsEmpty && (valueBits[bit >> 3] & (1 << (bit & 7))) != 0))
            {
                outputBits[row >> 3] |= (byte)(1 << (row & 7));
            }
        }

        return -1;
    }

    /// <summary>
    /// The gather with nullable codes, sixty-four rows of their validity at a time and no branch on
    /// a row.
    /// </summary>
    /// <returns>The row of the first out-of-range code under a valid row, or -1.</returns>
    /// <remarks>
    /// <para>
    /// A row's validity decides whether its code is read, and a branch on it mispredicts as often
    /// as the nulls fall irregularly. Here every row is gathered: a null row's code, and a code
    /// past the dictionary, reads entry zero instead, which a dictionary that is not empty holds,
    /// and the null rows are emptied once their word is done. A code past the dictionary under a
    /// valid row is the one fault; it is noted as the word goes and its row found after.
    /// </para>
    /// <para>
    /// A row is valid when its code is and its value is: the codes' own word when every value is
    /// valid, and otherwise each row's bit ANDed with its value's flag. The flags are a byte per
    /// dictionary entry expanded once when the dictionary is at most a quarter of the rows gathered
    /// from it, and read in the values' bitmap at each code otherwise: the expansion costs a pass
    /// over every value at each gather, and a row reading its bit costs a few operations more than a
    /// row reading its byte, which a dictionary of a quarter of the rows is where they cross. The
    /// output takes a word at a time.
    /// </para>
    /// </remarks>
    private static int MaskedWords<TCode, TValue>(
        ReadOnlySpan<TCode> codes, ReadOnlySpan<TValue> source, Span<TValue> target,
        ReadOnlySpan<byte> codeBits, int codeBitOffset,
        ReadOnlySpan<byte> valueBits, int valueBitOffset, bool valuesAllValid, uint limit,
        Span<byte> outputBits)
        where TCode : unmanaged
        where TValue : unmanaged
    {
        int entries = (int)limit;
        bool expand = !valuesAllValid && entries * 4L <= target.Length;
        Scratch<byte> flagScratch = new Scratch<byte>(expand ? entries : 0, default);
        try
        {
            Span<byte> flags = flagScratch.Span;
            if (expand)
            {
                for (int entry = 0; entry < entries; entry++)
                {
                    int at = valueBitOffset + entry;
                    flags[entry] = (byte)((valueBits[at >> 3] >> (at & 7)) & 1);
                }
            }

            ref TCode codeRef = ref MemoryMarshal.GetReference(codes);
            ref TValue sourceRef = ref MemoryMarshal.GetReference(source);
            ref TValue targetRef = ref MemoryMarshal.GetReference(target);
            ref byte flagRef = ref MemoryMarshal.GetReference(flags);

            // The caller has checked that the bitmap covers every value, so a code below the
            // dictionary's length, or the zero a null row's code is replaced by, reads inside it.
            ref byte bitRef = ref MemoryMarshal.GetReference(valueBits);
            bool bitmap = !valuesAllValid && !expand;
            for (int row = 0; row < target.Length; row += 64)
            {
                int span = Math.Min(64, target.Length - row);
                ulong all = BitWords.Mask(span);
                ulong valid = BitWords.Load(codeBits, codeBitOffset + row) & all;
                ref TValue rows = ref Unsafe.Add(ref targetRef, row);
                ref TCode wordCodes = ref Unsafe.Add(ref codeRef, row);
                ulong output;
                if (AllBelow(ref wordCodes, span, limit))
                {
                    // Every code of the word names an entry, the null rows' included: each row is
                    // gathered as it stands, and the null rows emptied after.
                    output = bitmap
                        ? GatherInsideBits(ref wordCodes, ref sourceRef, ref rows, ref bitRef, valueBitOffset, span) & valid
                        : valuesAllValid
                            ? GatherInside<TCode, TValue, AllValuesValid>(ref wordCodes, ref sourceRef, ref rows, ref flagRef, span) & valid
                            : GatherInside<TCode, TValue, ValuesFlagged>(ref wordCodes, ref sourceRef, ref rows, ref flagRef, span) & valid;
                }
                else
                {
                    bool faulted;
                    output = bitmap
                        ? GatherWordBits(
                            ref wordCodes, ref sourceRef, ref rows, ref bitRef, valueBitOffset, span, valid, limit, out faulted)
                        : valuesAllValid
                            ? GatherWord<TCode, TValue, AllValuesValid>(
                                ref wordCodes, ref sourceRef, ref rows, ref flagRef, span, valid, limit, out faulted)
                            : GatherWord<TCode, TValue, ValuesFlagged>(
                                ref wordCodes, ref sourceRef, ref rows, ref flagRef, span, valid, limit, out faulted);
                    if (faulted)
                    {
                        return FirstFault(codes, valid, limit, row, span);
                    }
                }

                for (ulong nulls = ~valid & all; nulls != 0; nulls &= nulls - 1)
                {
                    Unsafe.Add(ref rows, BitOperations.TrailingZeroCount(nulls)) = default;
                }

                if (!outputBits.IsEmpty)
                {
                    Span<byte> bytes = outputBits.Slice(row >> 3, (span + 7) >> 3);
                    for (int b = 0; b < bytes.Length; b++)
                    {
                        bytes[b] = (byte)(output >> (b * 8));
                    }
                }
            }

            return -1;
        }
        finally
        {
            flagScratch.Dispose();
        }
    }

    /// <summary>
    /// Gathers <paramref name="count"/> rows whose codes' validity is <paramref name="valid"/>,
    /// without a branch on a row; the rows' validity, and whether a valid row's code is past the
    /// dictionary.
    /// </summary>
    /// <remarks>
    /// Calls nothing, so that its state stays in registers. The null rows' slots are left holding
    /// entry zero, for the caller to empty.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong GatherWord<TCode, TValue, TValidity>(
        ref TCode codes, ref TValue source, ref TValue target, ref byte flags, int count, ulong valid,
        uint limit, out bool faulted)
        where TCode : unmanaged
        where TValue : unmanaged
        where TValidity : struct, IValueValidity
    {
        ulong output = 0;
        uint fault = 0;
        for (int k = 0; k < count; k++)
        {
            uint bit = (uint)(valid >> k) & 1;
            uint raw = WidenCode(Unsafe.Add(ref codes, k));
            uint inside = raw < limit ? 1u : 0u;
            fault |= bit & (inside ^ 1);
            uint code = raw & (0u - (bit & inside));
            Unsafe.Add(ref target, k) = Unsafe.Add(ref source, (nint)code);
            if (TValidity.Flagged)
            {
                output |= (ulong)(bit & Unsafe.Add(ref flags, (nint)code)) << k;
            }
        }

        faulted = fault != 0;
        return TValidity.Flagged ? output : valid;
    }

    /// <summary>
    /// <see cref="GatherWord{TCode, TValue, TValidity}"/> with each value's validity read in the
    /// values' bitmap at its code rather than in a byte per value.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong GatherWordBits<TCode, TValue>(
        ref TCode codes, ref TValue source, ref TValue target, ref byte bits, int bitOffset, int count,
        ulong valid, uint limit, out bool faulted)
        where TCode : unmanaged
        where TValue : unmanaged
    {
        ulong output = 0;
        uint fault = 0;
        for (int k = 0; k < count; k++)
        {
            uint bit = (uint)(valid >> k) & 1;
            uint raw = WidenCode(Unsafe.Add(ref codes, k));
            uint inside = raw < limit ? 1u : 0u;
            fault |= bit & (inside ^ 1);
            uint code = raw & (0u - (bit & inside));
            Unsafe.Add(ref target, k) = Unsafe.Add(ref source, (nint)code);
            output |= (ulong)(bit & ValueBit(ref bits, bitOffset, (nint)code)) << k;
        }

        faulted = fault != 0;
        return output;
    }

    /// <summary>
    /// The eight values at the codes, all loaded before any is stored into <paramref name="into"/>:
    /// stored as each was loaded, they go through one register, every load waiting on the store
    /// before it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8<TValue>(
        ref TValue into, ref TValue source, nint c0, nint c1, nint c2, nint c3, nint c4, nint c5, nint c6, nint c7)
        where TValue : unmanaged
    {
        TValue v0 = Unsafe.Add(ref source, c0);
        TValue v1 = Unsafe.Add(ref source, c1);
        TValue v2 = Unsafe.Add(ref source, c2);
        TValue v3 = Unsafe.Add(ref source, c3);
        TValue v4 = Unsafe.Add(ref source, c4);
        TValue v5 = Unsafe.Add(ref source, c5);
        TValue v6 = Unsafe.Add(ref source, c6);
        TValue v7 = Unsafe.Add(ref source, c7);
        into = v0;
        Unsafe.Add(ref into, 1) = v1;
        Unsafe.Add(ref into, 2) = v2;
        Unsafe.Add(ref into, 3) = v3;
        Unsafe.Add(ref into, 4) = v4;
        Unsafe.Add(ref into, 5) = v5;
        Unsafe.Add(ref into, 6) = v6;
        Unsafe.Add(ref into, 7) = v7;
    }

    /// <summary>The validity of the value at <paramref name="code"/> in its bitmap, as 0 or 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ValueBit(ref byte bits, int bitOffset, nint code)
    {
        nint at = bitOffset + code;
        return (uint)(Unsafe.Add(ref bits, at >> 3) >> (int)(at & 7)) & 1;
    }

    /// <summary>
    /// Gathers <paramref name="count"/> rows whose codes all name an entry; returns, a bit a row,
    /// whether each row's value is valid, every bit set when the values carry no validity.
    /// </summary>
    /// <remarks>
    /// Eight rows a step with no test and no select between them: the codes were proven in range
    /// before, so a row is its code's load, its value's load and its store, and its value's flag
    /// one load and one shifted or.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong GatherInside<TCode, TValue, TValidity>(
        ref TCode codes, ref TValue source, ref TValue target, ref byte flags, int count)
        where TCode : unmanaged
        where TValue : unmanaged
        where TValidity : struct, IValueValidity
    {
        ulong output = 0;
        int k = 0;
        for (; k <= count - 8; k += 8)
        {
            ref TCode at = ref Unsafe.Add(ref codes, k);
            nint c0 = (nint)WidenCode(at);
            nint c1 = (nint)WidenCode(Unsafe.Add(ref at, 1));
            nint c2 = (nint)WidenCode(Unsafe.Add(ref at, 2));
            nint c3 = (nint)WidenCode(Unsafe.Add(ref at, 3));
            nint c4 = (nint)WidenCode(Unsafe.Add(ref at, 4));
            nint c5 = (nint)WidenCode(Unsafe.Add(ref at, 5));
            nint c6 = (nint)WidenCode(Unsafe.Add(ref at, 6));
            nint c7 = (nint)WidenCode(Unsafe.Add(ref at, 7));

            Store8(ref Unsafe.Add(ref target, k), ref source, c0, c1, c2, c3, c4, c5, c6, c7);

            if (TValidity.Flagged)
            {
                uint mask = Unsafe.Add(ref flags, c0) |
                    ((uint)Unsafe.Add(ref flags, c1) << 1) |
                    ((uint)Unsafe.Add(ref flags, c2) << 2) |
                    ((uint)Unsafe.Add(ref flags, c3) << 3) |
                    ((uint)Unsafe.Add(ref flags, c4) << 4) |
                    ((uint)Unsafe.Add(ref flags, c5) << 5) |
                    ((uint)Unsafe.Add(ref flags, c6) << 6) |
                    ((uint)Unsafe.Add(ref flags, c7) << 7);
                output |= (ulong)mask << k;
            }
        }

        for (; k < count; k++)
        {
            nint code = (nint)WidenCode(Unsafe.Add(ref codes, k));
            Unsafe.Add(ref target, k) = Unsafe.Add(ref source, code);
            if (TValidity.Flagged)
            {
                output |= (ulong)Unsafe.Add(ref flags, code) << k;
            }
        }

        return TValidity.Flagged ? output : ulong.MaxValue;
    }

    /// <summary>
    /// <see cref="GatherInside{TCode, TValue, TValidity}"/> with each value's validity read in the
    /// values' bitmap at its code rather than in a byte per value.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong GatherInsideBits<TCode, TValue>(
        ref TCode codes, ref TValue source, ref TValue target, ref byte bits, int bitOffset, int count)
        where TCode : unmanaged
        where TValue : unmanaged
    {
        ulong output = 0;
        int k = 0;
        for (; k <= count - 8; k += 8)
        {
            ref TCode at = ref Unsafe.Add(ref codes, k);
            nint c0 = (nint)WidenCode(at);
            nint c1 = (nint)WidenCode(Unsafe.Add(ref at, 1));
            nint c2 = (nint)WidenCode(Unsafe.Add(ref at, 2));
            nint c3 = (nint)WidenCode(Unsafe.Add(ref at, 3));
            nint c4 = (nint)WidenCode(Unsafe.Add(ref at, 4));
            nint c5 = (nint)WidenCode(Unsafe.Add(ref at, 5));
            nint c6 = (nint)WidenCode(Unsafe.Add(ref at, 6));
            nint c7 = (nint)WidenCode(Unsafe.Add(ref at, 7));

            Store8(ref Unsafe.Add(ref target, k), ref source, c0, c1, c2, c3, c4, c5, c6, c7);

            uint mask = ValueBit(ref bits, bitOffset, c0) |
                (ValueBit(ref bits, bitOffset, c1) << 1) |
                (ValueBit(ref bits, bitOffset, c2) << 2) |
                (ValueBit(ref bits, bitOffset, c3) << 3) |
                (ValueBit(ref bits, bitOffset, c4) << 4) |
                (ValueBit(ref bits, bitOffset, c5) << 5) |
                (ValueBit(ref bits, bitOffset, c6) << 6) |
                (ValueBit(ref bits, bitOffset, c7) << 7);
            output |= (ulong)mask << k;
        }

        for (; k < count; k++)
        {
            nint code = (nint)WidenCode(Unsafe.Add(ref codes, k));
            Unsafe.Add(ref target, k) = Unsafe.Add(ref source, code);
            output |= (ulong)ValueBit(ref bits, bitOffset, code) << k;
        }

        return output;
    }

    /// <summary>
    /// Whether each of <paramref name="count"/> codes names an entry of a dictionary of
    /// <paramref name="limit"/>, a negative one never: a vector compare over the codes as unsigned
    /// integers, against a bound that leaves out a signed code's negative half.
    /// </summary>
    private static bool AllBelow<TCode>(ref TCode first, int count, uint limit)
        where TCode : unmanaged
    {
        bool signed = typeof(TCode) == typeof(sbyte) || typeof(TCode) == typeof(short) ||
            typeof(TCode) == typeof(int) || typeof(TCode) == typeof(long);
        int bits = Unsafe.SizeOf<TCode>() * 8;
        ulong span = signed ? 1UL << (bits - 1) : bits == 64 ? ulong.MaxValue : 1UL << bits;
        ulong bound = Math.Min(limit, span);
        return Unsafe.SizeOf<TCode>() switch
        {
            1 => Below(ref Unsafe.As<TCode, byte>(ref first), count, bound),
            2 => Below(ref Unsafe.As<TCode, ushort>(ref first), count, bound),
            4 => Below(ref Unsafe.As<TCode, uint>(ref first), count, bound),
            _ => Below(ref Unsafe.As<TCode, ulong>(ref first), count, bound),
        };
    }

    /// <summary>Whether each of <paramref name="count"/> unsigned values is below <paramref name="bound"/>.</summary>
    private static bool Below<T>(ref T first, int count, ulong bound)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>, IMinMaxValue<T>
    {
        if (bound > ulong.CreateTruncating(T.MaxValue))
        {
            return true;
        }

        T limit = T.CreateTruncating(bound);
        Vector128<T> limits = Vector128.Create(limit);
        Vector128<T> past = Vector128<T>.Zero;
        int k = 0;
        for (; k <= count - Vector128<T>.Count; k += Vector128<T>.Count)
        {
            past |= Vector128.GreaterThanOrEqual(Vector128.LoadUnsafe(ref first, (nuint)k), limits);
        }

        bool inside = past == Vector128<T>.Zero;
        for (; k < count; k++)
        {
            inside &= Unsafe.Add(ref first, k) < limit;
        }

        return inside;
    }

    /// <summary>The first valid row of a word whose code is past the dictionary; an error path.</summary>
    private static int FirstFault<TCode>(ReadOnlySpan<TCode> codes, ulong valid, uint limit, int row, int span)
        where TCode : unmanaged
    {
        for (int k = 0; k < span; k++)
        {
            if (((valid >> k) & 1) != 0 && WidenCode(codes[row + k]) >= limit)
            {
                return row + k;
            }
        }

        return row;
    }

    /// <summary>Whether a gather's values carry validity of their own, as a type.</summary>
    private interface IValueValidity
    {
        static abstract bool Flagged { get; }
    }

    /// <summary>Every value valid: a row is valid when its code is.</summary>
    private readonly struct AllValuesValid : IValueValidity
    {
        public static bool Flagged => false;
    }

    /// <summary>Values with validity: a row is valid when its code and its value are.</summary>
    private readonly struct ValuesFlagged : IValueValidity
    {
        public static bool Flagged => true;
    }

    private static int MaskedWide<TCode>(
        ReadOnlySpan<TCode> codes, ReadOnlySpan<byte> values, int width, int valuesLength,
        Span<byte> destination, int count,
        ReadOnlySpan<byte> codeBits, int codeBitOffset,
        ReadOnlySpan<byte> valueBits, int valueBitOffset, bool valuesAllValid,
        Span<byte> outputBits)
        where TCode : unmanaged
    {
        uint limit = (uint)valuesLength;
        bool codesAllValid = codeBits.IsEmpty;
        bool tracked = !outputBits.IsEmpty;

        for (int row = 0; row < count; row++)
        {
            if (!codesAllValid &&
                (codeBits[(codeBitOffset + row) >> 3] & (1 << ((codeBitOffset + row) & 7))) == 0)
            {
                destination.Slice(row * width, width).Clear();
                continue;
            }

            uint code = WidenCode(codes[row]);
            if (code >= limit)
            {
                return row;
            }

            values.Slice((int)code * width, width).CopyTo(destination.Slice(row * width, width));
            if (!tracked)
            {
                continue;
            }

            int bit = valueBitOffset + (int)code;
            if (valuesAllValid ||
                (!valueBits.IsEmpty && (valueBits[bit >> 3] & (1 << (bit & 7))) != 0))
            {
                outputBits[row >> 3] |= (byte)(1 << (row & 7));
            }
        }

        return -1;
    }

    /// <summary>
    /// Widens <paramref name="destination"/>'s length of codes to <see cref="uint"/>, checking every
    /// non-null code against <paramref name="valuesLength"/>, and writes the row validity of a
    /// dictionary kept encoded.
    /// </summary>
    /// <param name="codes">The codes, as their own physical type.</param>
    /// <param name="codesPType">The codes' physical type.</param>
    /// <param name="valuesLength">Rows in the dictionary.</param>
    /// <param name="destination">One code per row; a null code is written as 0.</param>
    /// <param name="codeBits">The codes' validity bitmap, or empty when every code is valid.</param>
    /// <param name="codeBitOffset">Bit position of row 0 in <paramref name="codeBits"/>.</param>
    /// <param name="valueBits">The values' validity bitmap, or empty when <paramref name="valuesAllValid"/> settles it.</param>
    /// <param name="valueBitOffset">Bit position of value 0 in <paramref name="valueBits"/>.</param>
    /// <param name="valuesAllValid">Whether every value row is valid.</param>
    /// <param name="outputBits">The row validity, starting all-clear; empty when no row can be null.</param>
    /// <returns>The row of the first out-of-range code, or -1.</returns>
    internal static int WidenCodes(
        ReadOnlySpan<byte> codes, PType codesPType, int valuesLength, Span<uint> destination,
        ReadOnlySpan<byte> codeBits, int codeBitOffset,
        ReadOnlySpan<byte> valueBits, int valueBitOffset, bool valuesAllValid,
        Span<byte> outputBits) => codesPType switch
        {
            PType.U8 => WidenTyped<byte>(
                codes, valuesLength, destination, codeBits, codeBitOffset, valueBits, valueBitOffset,
                valuesAllValid, outputBits),
            PType.U16 => WidenTyped<ushort>(
                codes, valuesLength, destination, codeBits, codeBitOffset, valueBits, valueBitOffset,
                valuesAllValid, outputBits),
            PType.U32 => WidenTyped<uint>(
                codes, valuesLength, destination, codeBits, codeBitOffset, valueBits, valueBitOffset,
                valuesAllValid, outputBits),
            PType.U64 => WidenTyped<ulong>(
                codes, valuesLength, destination, codeBits, codeBitOffset, valueBits, valueBitOffset,
                valuesAllValid, outputBits),
            PType.I8 => WidenTyped<sbyte>(
                codes, valuesLength, destination, codeBits, codeBitOffset, valueBits, valueBitOffset,
                valuesAllValid, outputBits),
            PType.I16 => WidenTyped<short>(
                codes, valuesLength, destination, codeBits, codeBitOffset, valueBits, valueBitOffset,
                valuesAllValid, outputBits),
            PType.I32 => WidenTyped<int>(
                codes, valuesLength, destination, codeBits, codeBitOffset, valueBits, valueBitOffset,
                valuesAllValid, outputBits),
            _ => WidenTyped<long>(
                codes, valuesLength, destination, codeBits, codeBitOffset, valueBits, valueBitOffset,
                valuesAllValid, outputBits),
        };

    /// <summary>
    /// Codes <see cref="FirstCodeOutside"/> judges at once, by their largest: 4 KB of them, which the first-level cache
    /// still holds when a block that fails is read again to name its row.
    /// </summary>
    private const int CodeBlock = 1_024;

    /// <summary>The first code at or above <paramref name="limit"/>, or -1.</summary>
    /// <param name="codes">Codes already 32 bits wide, a negative signed one reading as a large one.</param>
    /// <param name="limit">Rows in the dictionary.</param>
    /// <remarks>
    /// A block is compared once, its largest code against the bound: every code of a sound file is below it, so that a
    /// comparison and a branch a vector would each say the same thing. The codes of a block that fails are read one by
    /// one, which names the row.
    /// </remarks>
    internal static int FirstCodeOutside(ReadOnlySpan<uint> codes, uint limit)
    {
        int row = 0;
        while (row < codes.Length)
        {
            ReadOnlySpan<uint> block = codes.Slice(row, Math.Min(CodeBlock, codes.Length - row));
            if (LargestCode(block) >= limit)
            {
                int at = 0;
                while (block[at] < limit)
                {
                    at++;
                }

                return row + at;
            }

            row += block.Length;
        }

        return -1;
    }

    /// <summary>
    /// The largest of <paramref name="codes"/>, which are not empty, two of the widest vectors a step; the codes past the
    /// last whole step are read by vectors that overlap it.
    /// </summary>
    private static uint LargestCode(ReadOnlySpan<uint> codes)
    {
        ref uint source = ref MemoryMarshal.GetReference(codes);
        int row = 0;
        if (Vector512.IsHardwareAccelerated && codes.Length >= 32)
        {
            Vector512<uint> even = Vector512<uint>.Zero;
            Vector512<uint> odd = Vector512<uint>.Zero;
            for (; row + 32 <= codes.Length; row += 32)
            {
                even = Vector512.Max(even, Vector512.LoadUnsafe(ref source, (nuint)row));
                odd = Vector512.Max(odd, Vector512.LoadUnsafe(ref source, (nuint)(row + 16)));
            }

            even = Vector512.Max(even, Vector512.LoadUnsafe(ref source, (nuint)(codes.Length - 32)));
            odd = Vector512.Max(odd, Vector512.LoadUnsafe(ref source, (nuint)(codes.Length - 16)));
            Vector512<uint> both = Vector512.Max(even, odd);
            return LargestLane(Vector256.Max(both.GetLower(), both.GetUpper()));
        }

        if (Vector256.IsHardwareAccelerated && codes.Length >= 16)
        {
            Vector256<uint> even = Vector256<uint>.Zero;
            Vector256<uint> odd = Vector256<uint>.Zero;
            for (; row + 16 <= codes.Length; row += 16)
            {
                even = Vector256.Max(even, Vector256.LoadUnsafe(ref source, (nuint)row));
                odd = Vector256.Max(odd, Vector256.LoadUnsafe(ref source, (nuint)(row + 8)));
            }

            even = Vector256.Max(even, Vector256.LoadUnsafe(ref source, (nuint)(codes.Length - 16)));
            odd = Vector256.Max(odd, Vector256.LoadUnsafe(ref source, (nuint)(codes.Length - 8)));
            return LargestLane(Vector256.Max(even, odd));
        }

        if (Vector128.IsHardwareAccelerated && codes.Length >= 8)
        {
            Vector128<uint> even = Vector128<uint>.Zero;
            Vector128<uint> odd = Vector128<uint>.Zero;
            for (; row + 8 <= codes.Length; row += 8)
            {
                even = Vector128.Max(even, Vector128.LoadUnsafe(ref source, (nuint)row));
                odd = Vector128.Max(odd, Vector128.LoadUnsafe(ref source, (nuint)(row + 4)));
            }

            even = Vector128.Max(even, Vector128.LoadUnsafe(ref source, (nuint)(codes.Length - 8)));
            odd = Vector128.Max(odd, Vector128.LoadUnsafe(ref source, (nuint)(codes.Length - 4)));
            return LargestLane(Vector128.Max(even, odd));
        }

        uint largest = 0;
        for (; row < codes.Length; row++)
        {
            largest = Math.Max(largest, codes[row]);
        }

        return largest;
    }

    /// <summary>The largest lane of <paramref name="lanes"/>.</summary>
    private static uint LargestLane(Vector256<uint> lanes) => LargestLane(Vector128.Max(lanes.GetLower(), lanes.GetUpper()));

    /// <summary>The largest lane of <paramref name="lanes"/>.</summary>
    private static uint LargestLane(Vector128<uint> lanes)
    {
        Vector128<uint> halves = Vector128.Max(lanes, Vector128.Shuffle(lanes, Vector128.Create(2u, 3, 0, 1)));
        return Vector128.Max(halves, Vector128.Shuffle(halves, Vector128.Create(1u, 0, 3, 2))).ToScalar();
    }

    private static int WidenTyped<TCode>(
        ReadOnlySpan<byte> codes, int valuesLength, Span<uint> destination,
        ReadOnlySpan<byte> codeBits, int codeBitOffset,
        ReadOnlySpan<byte> valueBits, int valueBitOffset, bool valuesAllValid,
        Span<byte> outputBits)
        where TCode : unmanaged
    {
        ReadOnlySpan<TCode> typed = MemoryMarshal.Cast<byte, TCode>(codes)[..destination.Length];
        uint limit = (uint)valuesLength;
        bool tracked = !outputBits.IsEmpty;
        if (codeBits.IsEmpty && !tracked)
        {
            return WidenDense(typed, limit, destination);
        }

        bool codesAllValid = codeBits.IsEmpty;
        int row = 0;
        if (Avx2.IsSupported && (!tracked || valuesAllValid)
            && (typeof(TCode) == typeof(byte) || typeof(TCode) == typeof(ushort) || typeof(TCode) == typeof(uint) || typeof(TCode) == typeof(int)))
        {
            // Whole words of rows; the rest, or a group holding a valid code past the dictionary, a row at a time from
            // where it stopped, which names the code's row.
            row = WidenWords(typed, limit, destination, codeBits, codeBitOffset, outputBits);
        }

        for (; row < destination.Length; row++)
        {
            if (!codesAllValid &&
                (codeBits[(codeBitOffset + row) >> 3] & (1 << ((codeBitOffset + row) & 7))) == 0)
            {
                // A null position may carry any code at all, so it is never read.
                destination[row] = 0;
                continue;
            }

            uint code = WidenCode(typed[row]);
            if (code >= limit)
            {
                return row;
            }

            destination[row] = code;
            if (!tracked)
            {
                continue;
            }

            int bit = valueBitOffset + (int)code;
            if (valuesAllValid ||
                (!valueBits.IsEmpty && (valueBits[bit >> 3] & (1 << (bit & 7))) != 0))
            {
                outputBits[row >> 3] |= (byte)(1 << (row & 7));
            }
        }

        return -1;
    }

    /// <summary>
    /// The widen of codes with a validity of their own, or rows whose validity is tracked over values all valid, a word of
    /// 64 rows at a time on AVX2, eight rows a group: the codes widened whole, a null row's whatever it holds, checked under
    /// <paramref name="limit"/> on the valid rows alone, a null row's lane cleared, and the rows' validity written as the
    /// word of the codes' own. A row at a time, its bits tested one by one, took 2.17 ns a code. The rows done: the whole
    /// words, or the first row of a group holding a valid code past the dictionary, which the caller's loop then names.
    /// </summary>
    private static int WidenWords<TCode>(
        ReadOnlySpan<TCode> codes, uint limit, Span<uint> destination, ReadOnlySpan<byte> codeBits, int codeBitOffset, Span<byte> outputBits)
        where TCode : unmanaged
    {
        ref TCode source = ref MemoryMarshal.GetReference(codes);
        ref uint target = ref MemoryMarshal.GetReference(destination);
        Vector256<uint> laneBits = Vector256.Create(1u, 2, 4, 8, 16, 32, 64, 128);
        Vector256<uint> bound = Vector256.Create(limit);
        int row = 0;
        for (; row + 64 <= destination.Length; row += 64)
        {
            ulong valid = codeBits.IsEmpty ? ulong.MaxValue : BitWords.Load(codeBits, codeBitOffset + row);
            for (int group = 0; group < 8; group++)
            {
                int at = row + (8 * group);
                ref byte from = ref Unsafe.As<TCode, byte>(ref Unsafe.Add(ref source, at));
                Vector256<uint> wide = typeof(TCode) == typeof(byte)
                    ? Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref from)).AsByte()).AsUInt32()
                    : typeof(TCode) == typeof(ushort)
                        ? Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref from).AsUInt16()).AsUInt32()
                        : Vector256.LoadUnsafe(ref from).AsUInt32();
                Vector256<uint> lanes = Vector256.Equals(Vector256.Create((uint)(valid >> (8 * group)) & 0xFF) & laneBits, laneBits);
                if ((Vector256.GreaterThanOrEqual(wide, bound) & lanes) != Vector256<uint>.Zero)
                {
                    return at;
                }

                (wide & lanes).StoreUnsafe(ref target, (nuint)at);
            }

            if (!outputBits.IsEmpty)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(outputBits.Slice(row >> 3, sizeof(ulong)), valid);
            }
        }

        return row;
    }

    /// <summary>The widen with no validity on either side: a vector pass for the narrow codes, then the rest.</summary>
    private static int WidenDense<TCode>(ReadOnlySpan<TCode> codes, uint limit, Span<uint> destination)
        where TCode : unmanaged
    {
        // The vector pass stops at the first block holding a code out of range, and the scalar loop
        // resumes there, so the row it reports is the exact one.
        int row = 0;
        if (typeof(TCode) == typeof(byte))
        {
            row = WidenBytes(MemoryMarshal.Cast<TCode, byte>(codes), limit, destination);
        }
        else if (typeof(TCode) == typeof(ushort))
        {
            row = WidenShorts(MemoryMarshal.Cast<TCode, ushort>(codes), limit, destination);
        }
        else if (typeof(TCode) == typeof(uint) || typeof(TCode) == typeof(int))
        {
            // An int below zero is past any dictionary as unsigned, as WidenCode makes it.
            row = CopyInts(MemoryMarshal.Cast<TCode, uint>(codes), limit, destination);
        }

        for (; row < destination.Length; row++)
        {
            uint code = WidenCode(codes[row]);
            if (code >= limit)
            {
                return row;
            }

            destination[row] = code;
        }

        return -1;
    }

    /// <summary>
    /// The codes of 32 bits, which are the dictionary's indices as they stand: each block checked under
    /// <paramref name="limit"/> and copied whole, sixteen or eight a vector, where a row at a time tested and stored each.
    /// The rows copied; the scalar loop resumes at a block holding a code out of range.
    /// </summary>
    private static int CopyInts(ReadOnlySpan<uint> codes, uint limit, Span<uint> destination)
    {
        ref uint source = ref MemoryMarshal.GetReference(codes);
        ref uint target = ref MemoryMarshal.GetReference(destination);
        int row = 0;
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<uint> bound = Vector512.Create(limit);
            for (; row + 16 <= destination.Length; row += 16)
            {
                Vector512<uint> block = Vector512.LoadUnsafe(ref source, (nuint)row);
                if (Vector512.GreaterThanOrEqualAny(block, bound))
                {
                    return row;
                }

                block.StoreUnsafe(ref target, (nuint)row);
            }

            return row;
        }

        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<uint> bound = Vector256.Create(limit);
            for (; row + 8 <= destination.Length; row += 8)
            {
                Vector256<uint> block = Vector256.LoadUnsafe(ref source, (nuint)row);
                if (Vector256.GreaterThanOrEqualAny(block, bound))
                {
                    return row;
                }

                block.StoreUnsafe(ref target, (nuint)row);
            }

            return row;
        }

        if (Vector128.IsHardwareAccelerated)
        {
            Vector128<uint> bound = Vector128.Create(limit);
            for (; row + 4 <= destination.Length; row += 4)
            {
                Vector128<uint> block = Vector128.LoadUnsafe(ref source, (nuint)row);
                if (Vector128.GreaterThanOrEqualAny(block, bound))
                {
                    return row;
                }

                block.StoreUnsafe(ref target, (nuint)row);
            }
        }

        return row;
    }

    private static int WidenBytes(ReadOnlySpan<byte> codes, uint limit, Span<uint> destination)
    {
        if (!Vector128.IsHardwareAccelerated)
        {
            return 0;
        }

        // A byte code is always below 256, so only a smaller dictionary needs the compare.
        bool bounded = limit < 256;
        Vector128<byte> bound = Vector128.Create((byte)Math.Min(limit, 255u));
        ref byte source = ref MemoryMarshal.GetReference(codes);
        ref uint target = ref MemoryMarshal.GetReference(destination);
        int row = 0;
        if (Avx512F.IsSupported)
        {
            // Sixteen codes widened by one vpmovzxbd and stored whole, where the ladder of widens
            // below takes three and four stores.
            for (; row + 16 <= destination.Length; row += 16)
            {
                Vector128<byte> block = Vector128.LoadUnsafe(ref source, (nuint)row);
                if (bounded && Vector128.GreaterThanOrEqualAny(block, bound))
                {
                    return row;
                }

                Avx512F.ConvertToVector512UInt32(block).StoreUnsafe(ref target, (nuint)row);
            }

            return row;
        }

        for (; row + 16 <= destination.Length; row += 16)
        {
            Vector128<byte> block = Vector128.LoadUnsafe(ref source, (nuint)row);
            if (bounded && Vector128.GreaterThanOrEqualAny(block, bound))
            {
                return row;
            }

            (Vector128<ushort> low, Vector128<ushort> high) = Vector128.Widen(block);
            (Vector128<uint> first, Vector128<uint> second) = Vector128.Widen(low);
            (Vector128<uint> third, Vector128<uint> fourth) = Vector128.Widen(high);
            first.StoreUnsafe(ref target, (nuint)row);
            second.StoreUnsafe(ref target, (nuint)(row + 4));
            third.StoreUnsafe(ref target, (nuint)(row + 8));
            fourth.StoreUnsafe(ref target, (nuint)(row + 12));
        }

        return row;
    }

    private static int WidenShorts(ReadOnlySpan<ushort> codes, uint limit, Span<uint> destination)
    {
        if (!Vector128.IsHardwareAccelerated)
        {
            return 0;
        }

        bool bounded = limit < 65536;
        Vector128<ushort> bound = Vector128.Create((ushort)Math.Min(limit, 65535u));
        ref ushort source = ref MemoryMarshal.GetReference(codes);
        ref uint target = ref MemoryMarshal.GetReference(destination);
        int row = 0;
        if (Avx512F.IsSupported)
        {
            // Sixteen codes widened by one vpmovzxwd and stored whole.
            Vector256<ushort> wide = Vector256.Create((ushort)Math.Min(limit, 65535u));
            for (; row + 16 <= destination.Length; row += 16)
            {
                Vector256<ushort> block = Vector256.LoadUnsafe(ref source, (nuint)row);
                if (bounded && Vector256.GreaterThanOrEqualAny(block, wide))
                {
                    return row;
                }

                Avx512F.ConvertToVector512UInt32(block).StoreUnsafe(ref target, (nuint)row);
            }

            return row;
        }

        for (; row + 8 <= destination.Length; row += 8)
        {
            Vector128<ushort> block = Vector128.LoadUnsafe(ref source, (nuint)row);
            if (bounded && Vector128.GreaterThanOrEqualAny(block, bound))
            {
                return row;
            }

            (Vector128<uint> low, Vector128<uint> high) = Vector128.Widen(block);
            low.StoreUnsafe(ref target, (nuint)row);
            high.StoreUnsafe(ref target, (nuint)(row + 4));
        }

        return row;
    }

    /// <summary>
    /// Reads code <paramref name="index"/> as an unsigned value, saturating a negative or
    /// over-large one to <see cref="uint.MaxValue"/> so the caller's range check rejects it.
    /// </summary>
    /// <param name="codes">The codes.</param>
    /// <param name="codesPType">Their physical type.</param>
    /// <param name="index">The code, already bounds-checked.</param>
    internal static uint CodeAt(ReadOnlySpan<byte> codes, PType codesPType, int index) =>
        codesPType switch
        {
            PType.U8 => codes[index],
            PType.U16 => MemoryMarshal.Cast<byte, ushort>(codes)[index],
            PType.U32 => MemoryMarshal.Cast<byte, uint>(codes)[index],
            PType.U64 => Widen(MemoryMarshal.Cast<byte, ulong>(codes)[index]),
            PType.I8 => Widen((long)MemoryMarshal.Cast<byte, sbyte>(codes)[index]),
            PType.I16 => Widen((long)MemoryMarshal.Cast<byte, short>(codes)[index]),
            PType.I32 => Widen((long)MemoryMarshal.Cast<byte, int>(codes)[index]),
            _ => Widen(MemoryMarshal.Cast<byte, long>(codes)[index]),
        };

    private static int GatherCodes<TCode>(
        ReadOnlySpan<byte> codes, ReadOnlySpan<byte> values, int width, int valuesLength,
        Span<byte> destination, int count)
        where TCode : unmanaged
    {
        // A small dictionary of narrow values through byte codes is a shuffle: the rows it takes
        // are the caller's no longer, and the rest, a bad code's block included, go on below.
        int done = typeof(TCode) == typeof(byte) ? Permuted(codes[..count], values, width, valuesLength, destination) : 0;
        if (done == count)
        {
            return -1;
        }

        ReadOnlySpan<TCode> typed = MemoryMarshal.Cast<byte, TCode>(codes)[done..count];
        Span<byte> rest = destination[(done * width)..];
        int left = count - done;
        int bad = width switch
        {
            1 => GatherCore<TCode, byte>(typed, values, valuesLength, rest, left),
            2 => GatherCore<TCode, ushort>(typed, values, valuesLength, rest, left),
            4 => GatherCore<TCode, uint>(typed, values, valuesLength, rest, left),
            8 => GatherCore<TCode, ulong>(typed, values, valuesLength, rest, left),
            16 => GatherCore<TCode, Vector128<byte>>(typed, values, valuesLength, rest, left),
            32 => GatherCore<TCode, Block32>(typed, values, valuesLength, rest, left),
            _ => GatherWide(typed, values, width, valuesLength, rest, left),
        };
        return bad < 0 ? -1 : bad + done;
    }

    /// <summary>
    /// Gathers whole blocks of rows through byte codes by permuting a dictionary held in two
    /// registers, where there are 512-bit permutes and the dictionary fits them: up to 128 values
    /// of one byte, 64 of two, 32 of four or 16 of eight.
    /// </summary>
    /// <returns>
    /// The rows written, a multiple of the block, stopping short of the first block with a code
    /// at or past <paramref name="valuesLength"/>; the caller finds that code and does the rest.
    /// </returns>
    /// <remarks>
    /// A block is 64 bytes of output: 64 codes permuting bytes, 32 widened to words, 16 to
    /// doublewords or 8 to quadwords, each widening one <c>vpmovzx</c> and each block one
    /// two-table permute and one store, where the scalar gather is a load and a store a row. The
    /// codes are bounded before they index, as everywhere: the permute reads only the index bits
    /// that address the two tables, so an unchecked code would wrap onto a value it does not name.
    /// </remarks>
    private static int Permuted(ReadOnlySpan<byte> codes, ReadOnlySpan<byte> values, int width, int valuesLength, Span<byte> destination)
    {
        if (!Avx512Vbmi.IsSupported || width is not (1 or 2 or 4 or 8) || valuesLength == 0 || valuesLength * width > 128)
        {
            return 0;
        }

        // The blocks store by reference: the destination holds every row's value, one comparison a call.
        int count = codes.Length;
        if ((long)count * width > destination.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(destination), $"{count} values of {width} bytes do not fit the {destination.Length} bytes given for them.");
        }
        Span<byte> table = stackalloc byte[128];
        table.Clear();
        values[..(valuesLength * width)].CopyTo(table);
        Vector512<byte> lower = Vector512.Create<byte>(table[..64]);
        Vector512<byte> upper = Vector512.Create<byte>(table[64..]);
        ref byte from = ref MemoryMarshal.GetReference(codes);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        byte limit = (byte)valuesLength;
        int row = 0;
        switch (width)
        {
            case 1:
            {
                Vector512<byte> bound = Vector512.Create(limit);
                for (; row <= count - 64; row += 64)
                {
                    Vector512<byte> block = Vector512.LoadUnsafe(ref from, (nuint)row);
                    if (Vector512.GreaterThanOrEqualAny(block, bound))
                    {
                        break;
                    }

                    Avx512Vbmi.PermuteVar64x8x2(lower, block, upper).StoreUnsafe(ref into, (nuint)row);
                }

                break;
            }

            case 2:
            {
                Vector256<byte> bound = Vector256.Create(limit);
                for (; row <= count - 32; row += 32)
                {
                    Vector256<byte> block = Vector256.LoadUnsafe(ref from, (nuint)row);
                    if (Vector256.GreaterThanOrEqualAny(block, bound))
                    {
                        break;
                    }

                    Avx512BW.PermuteVar32x16x2(lower.AsUInt16(), Avx512BW.ConvertToVector512UInt16(block), upper.AsUInt16())
                        .AsByte().StoreUnsafe(ref into, (nuint)(row * 2));
                }

                break;
            }

            case 4:
            {
                Vector128<byte> bound = Vector128.Create(limit);
                for (; row <= count - 16; row += 16)
                {
                    Vector128<byte> block = Vector128.LoadUnsafe(ref from, (nuint)row);
                    if (Vector128.GreaterThanOrEqualAny(block, bound))
                    {
                        break;
                    }

                    Avx512F.PermuteVar16x32x2(lower.AsUInt32(), Avx512F.ConvertToVector512UInt32(block), upper.AsUInt32())
                        .AsByte().StoreUnsafe(ref into, (nuint)(row * 4));
                }

                break;
            }

            default:
            {
                Vector128<byte> bound = Vector128.Create(limit);
                for (; row <= count - 8; row += 8)
                {
                    // Eight codes in the low half and zeros above, which the bound, at least one, passes.
                    Vector128<byte> block = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref from, row))).AsByte();
                    if (Vector128.GreaterThanOrEqualAny(block, bound))
                    {
                        break;
                    }

                    Avx512F.PermuteVar8x64x2(lower.AsUInt64(), Avx512F.ConvertToVector512UInt64(block), upper.AsUInt64())
                        .AsByte().StoreUnsafe(ref into, (nuint)(row * 8));
                }

                break;
            }
        }

        return row;
    }

    private static int GatherCore<TCode, TValue>(
        ReadOnlySpan<TCode> codes, ReadOnlySpan<byte> values, int valuesLength,
        Span<byte> destination, int count)
        where TCode : unmanaged
        where TValue : unmanaged
    {
        ReadOnlySpan<TValue> source = MemoryMarshal.Cast<byte, TValue>(values)[..valuesLength];
        Span<TValue> target = MemoryMarshal.Cast<byte, TValue>(destination)[..count];
        uint limit = (uint)valuesLength;
        ref TCode codeRef = ref MemoryMarshal.GetReference(codes);
        ref TValue sourceRef = ref MemoryMarshal.GetReference(source);
        ref TValue targetRef = ref MemoryMarshal.GetReference(target);

        // Eight rows a step, their codes checked against the limit and then gathered with no test
        // between: a row a step spent as much on the loop and its test as on the copy, and ran a
        // third slower or faster with where the code happened to land in memory. Each code has a
        // test of its own, false on every valid row and so always predicted, where the largest of
        // the eight would be a chain of comparisons whose outcome follows the data. A bad code is
        // found in its step, and the caller raises on it, so the rows of that step are not written.
        //
        // The eight values are all loaded before any is stored (`Store8`): a million sixteen-byte
        // rows took 314 µs on an Apple M4 Pro stored as each was loaded, against 209 this way.
        int whole = target.Length & ~7;
        for (int block = 0; block < whole; block += 8)
        {
            ref TCode at = ref Unsafe.Add(ref codeRef, block);
            uint c0 = WidenCode(at);
            uint c1 = WidenCode(Unsafe.Add(ref at, 1));
            uint c2 = WidenCode(Unsafe.Add(ref at, 2));
            uint c3 = WidenCode(Unsafe.Add(ref at, 3));
            uint c4 = WidenCode(Unsafe.Add(ref at, 4));
            uint c5 = WidenCode(Unsafe.Add(ref at, 5));
            uint c6 = WidenCode(Unsafe.Add(ref at, 6));
            uint c7 = WidenCode(Unsafe.Add(ref at, 7));
            if (c0 >= limit || c1 >= limit || c2 >= limit || c3 >= limit ||
                c4 >= limit || c5 >= limit || c6 >= limit || c7 >= limit)
            {
                return FirstOutOfRange(ref at, block, limit);
            }

            Store8(ref Unsafe.Add(ref targetRef, block), ref sourceRef, (nint)c0, (nint)c1, (nint)c2, (nint)c3, (nint)c4, (nint)c5, (nint)c6, (nint)c7);
        }

        for (int row = whole; row < target.Length; row++)
        {
            uint code = WidenCode(Unsafe.Add(ref codeRef, row));
            if (code >= limit)
            {
                return row;
            }

            Unsafe.Add(ref targetRef, row) = Unsafe.Add(ref sourceRef, (nint)code);
        }

        return -1;
    }

    /// <summary>The row of the first code of a block of eight at or past <paramref name="limit"/>, one being.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FirstOutOfRange<TCode>(ref TCode block, int first, uint limit)
        where TCode : unmanaged
    {
        int k = 0;
        while (WidenCode(Unsafe.Add(ref block, k)) < limit)
        {
            k++;
        }

        return first + k;
    }

    /// <summary>The widths no primitive covers: decimals of an odd storage, if one ever appears.</summary>
    private static int GatherWide<TCode>(
        ReadOnlySpan<TCode> codes, ReadOnlySpan<byte> values, int width, int valuesLength,
        Span<byte> destination, int count)
        where TCode : unmanaged
    {
        uint limit = (uint)valuesLength;
        for (int row = 0; row < count; row++)
        {
            uint code = WidenCode(codes[row]);
            if (code >= limit)
            {
                return row;
            }

            values.Slice((int)code * width, width).CopyTo(destination.Slice(row * width, width));
        }

        return -1;
    }

    /// <summary>
    /// Widens one code to <see cref="uint"/>, saturating anything outside its range so the range
    /// check rejects it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A negative code must saturate up, not down, so that the caller's range check refuses it.
    /// Truncating would be a silent correctness change: a large negative code truncates to 0 and
    /// would gather row 0 from a file that declares nonsense. <see cref="uint"/>'s own
    /// <c>CreateSaturating</c> is no good here either, since it clamps negatives to 0.
    /// </para>
    /// <para>
    /// <c>Unsafe.As</c> rather than a cast through <c>object</c>: the typeof comparisons are
    /// compile-time constants for a value-type instantiation and the JIT drops the dead branches,
    /// but a cast through <c>object</c> would box on every row before it did so.
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint WidenCode<TCode>(TCode code)
        where TCode : unmanaged
    {
        if (typeof(TCode) == typeof(byte))
        {
            return Unsafe.As<TCode, byte>(ref code);
        }

        if (typeof(TCode) == typeof(ushort))
        {
            return Unsafe.As<TCode, ushort>(ref code);
        }

        if (typeof(TCode) == typeof(uint))
        {
            return Unsafe.As<TCode, uint>(ref code);
        }

        if (typeof(TCode) == typeof(ulong))
        {
            return Widen(Unsafe.As<TCode, ulong>(ref code));
        }

        if (typeof(TCode) == typeof(sbyte))
        {
            return Widen((long)Unsafe.As<TCode, sbyte>(ref code));
        }

        if (typeof(TCode) == typeof(short))
        {
            return Widen((long)Unsafe.As<TCode, short>(ref code));
        }

        if (typeof(TCode) == typeof(int))
        {
            return Widen((long)Unsafe.As<TCode, int>(ref code));
        }

        return Widen(Unsafe.As<TCode, long>(ref code));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Widen(ulong value) => value > uint.MaxValue ? uint.MaxValue : (uint)value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Widen(long value) =>
        value < 0 || value > uint.MaxValue ? uint.MaxValue : (uint)value;

    /// <summary>32 bytes moved as one unit, for an <c>i256</c> decimal.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Block32
    {
        private Vector128<byte> _low;
        private Vector128<byte> _high;
    }
}
