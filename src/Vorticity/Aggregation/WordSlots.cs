using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Vorticity.Buffers;

namespace Vorticity.Aggregating;

/// <summary>A word's hash, whose top bits are its home slot.</summary>
/// <typeparam name="TWord">The word: <see cref="ulong"/>, <see cref="UInt128"/> or <see cref="PackedTuple"/>.</typeparam>
internal interface IWordHash<TWord>
    where TWord : unmanaged
{
    static abstract ulong Of(TWord word);
}

/// <summary>
/// The rows of a batch found in a table of words by open addressing, a window of them at once: the table's slots, a power of
/// two of them, each hold the number of a group plus one in as many low bits as number the slots, the hash's bits below the
/// home's above it, and zero for none; its words lie by group.
/// </summary>
internal static class WordSlots
{
    /// <summary>The rows whose groups are read at their home slots at once, before the lookups of those left.</summary>
    internal const int Window = 256;

    /// <summary>The selected rows of a window under which they are looked up one at a time: one in four.</summary>
    internal static bool Sparse(ReadOnlySpan<ulong> selection, int start, int end) =>
        !selection.IsEmpty && RowMasks.Count(selection, start, end) * 4 < end - start;

    /// <summary>
    /// Each word's group where the word sits in its home slot, -1 where it does not, past its home or new; whether one does
    /// not. No branch on what a slot holds: the reads of a window go out together, each word's slot and its group's word, where
    /// a lookup waits on its own, its branch on the slot unknown until the line comes.
    /// </summary>
    /// <remarks>
    /// The groups found here are the rows': read ahead for their lines alone, then found again, each row was hashed and
    /// compared twice. The reads that go out together are those of the rows a core holds at once, fewer the more it does with
    /// each: past <see cref="AskedSlots"/> the slots of the window are asked for first, which holds none of them back.
    /// </remarks>
    internal static bool FindAtHome<TWord, THash>(Block<uint> slots, Block<TWord> keys, ReadOnlySpan<TWord> words, Span<int> groups)
        where TWord : unmanaged
        where THash : struct, IWordHash<TWord>
    {
        if (keys.IsEmpty)
        {
            // Before the first group: every word is new.
            groups[..words.Length].Fill(-1);
            return !words.IsEmpty;
        }

        int bits = BitOperations.Log2((uint)slots.Length);
        uint mask = (uint)slots.Length - 1;
        ref uint first = ref slots.GetReference();
        if (Sse.IsSupported && slots.Length >= AskedSlots)
        {
            Ask<TWord, THash>(ref first, bits, words);
        }

        ref TWord held = ref keys.GetReference();
        groups = groups[..words.Length];
        int any = 0;
        for (int i = 0; i < words.Length; i++)
        {
            // The slot at home, and when its bits agree, the word of its group, the first group's otherwise.
            uint top = (uint)(THash.Of(words[i]) >> 32);
            uint seen = Unsafe.Add(ref first, (nint)(top >> (32 - bits)));
            uint agrees = (uint)-Unsafe.BitCast<bool, byte>((seen & ~mask) == (top << bits));
            uint number = seen & mask & agrees;
            uint at = number - Unsafe.BitCast<bool, byte>(number != 0);
            int group = ((int)number & -Same(in Unsafe.Add(ref held, (nint)at), in words[i])) - 1;
            groups[i] = group;
            any |= group;
        }

        return any < 0;
    }

    /// <summary>The slots from which a window's are asked for before they are read: 256 KiB of them, past the first level of cache and most of a lane's second.</summary>
    private const int AskedSlots = 1 << 16;

    /// <summary>Asks the caches for the home slot of each word.</summary>
    private static unsafe void Ask<TWord, THash>(ref uint first, int bits, ReadOnlySpan<TWord> words)
        where TWord : unmanaged
        where THash : struct, IWordHash<TWord>
    {
        for (int i = 0; i < words.Length; i++)
        {
            Sse.Prefetch0(Unsafe.AsPointer(ref Unsafe.Add(ref first, (nint)(THash.Of(words[i]) >> (64 - bits)))));
        }
    }

    /// <summary>
    /// The places in a window, from row <paramref name="start"/>, of the selected rows <see cref="FindAtHome"/> left, in the
    /// rows' order, gathered without a branch; how many. <paramref name="left"/> holds a window.
    /// </summary>
    internal static int Left(ReadOnlySpan<int> groups, ReadOnlySpan<ulong> selection, int start, Span<int> left)
    {
        int count = 0;
        if (selection.IsEmpty)
        {
            for (int i = 0; i < groups.Length; i++)
            {
                left[count] = i;
                count += groups[i] >>> 31;
            }

            return count;
        }

        for (int i = 0; i < groups.Length; i++)
        {
            int row = start + i;
            left[count] = i;
            count += (groups[i] >>> 31) & (int)(selection[row >> 6] >> (row & 63));
        }

        return count;
    }

    /// <summary>1 when two words are equal, 0 otherwise, with no branch.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Same<TWord>(ref readonly TWord a, ref readonly TWord b)
        where TWord : unmanaged
    {
        ref ulong x = ref Unsafe.As<TWord, ulong>(ref Unsafe.AsRef(in a));
        ref ulong y = ref Unsafe.As<TWord, ulong>(ref Unsafe.AsRef(in b));
        ulong apart = x ^ y;
        for (int w = 1; w < Unsafe.SizeOf<TWord>() / sizeof(ulong); w++)
        {
            apart |= Unsafe.Add(ref x, w) ^ Unsafe.Add(ref y, w);
        }

        return Unsafe.BitCast<bool, byte>(apart == 0);
    }
}
