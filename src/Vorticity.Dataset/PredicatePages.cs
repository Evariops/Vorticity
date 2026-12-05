using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.Dataset;

/// <summary>
/// The granules of an object where a filter evaluated on its rows kept one, a filter's pages (spec D, 5): a bit a granule of
/// the object's scan, kept by the session's synopsis cache when it has one, by the handle otherwise, what it holds above a
/// floor taken back by the registry of kept memory (no table that grows for the handle's life), so that the filter asked
/// again starts its scan's pruning from them, a source of the granules' algebra (spec D, 4.1), the granules between never
/// read. A sealed dataset's are drawn from its rows' plaintext: its handle keeps them, and its caller hands no cache. An
/// object never changes, so its pages stay exact as long as it lives, under the identity its postscript carries.
/// </summary>
/// <remarks>
/// A filter that kept rows in more than half the object's granules keeps no pages, which would spare little; and when they
/// lie in half its blocks of 1 024 or more too, it is noted wide there: a read of the object in two passes would read most of
/// it twice (<see cref="TwoPhaseReads"/>). In the cache, the words are followed by their XXH3-128, which a read checks.
/// </remarks>
internal sealed class PredicatePages
{
    /// <summary>The bytes a filter's pages in an object are counted at besides its words: its key, its array and its slot.</summary>
    private const int PagesOverhead = 96;

    /// <summary>The bytes a note that a filter is wide in an object is counted at.</summary>
    private const int WideBytes = 64;

    // The pages the handle keeps, least used first out when the registry asks: a filter whose literals change at every question,
    // a sliding window of time, made a table that grew for the handle's life, objects compacted away included.
    private readonly ClockMemo<(UInt128 Object, UInt128 Filter), ulong[]> _held;

    // The filters whose pages in an object would spare little: their questions read the object whole, in one pass.
    private readonly ClockMemo<(UInt128 Object, UInt128 Filter), bool> _wide;

    /// <summary>The bytes the pages and the wide notes hold now.</summary>
    internal long Held => _held.Held + _wide.Held;

    /// <summary>Pages kept in <paramref name="budget"/> bytes at most, an eighth more for the wide notes; none for 0, the session's cache then alone.</summary>
    internal PredicatePages(long budget)
        : this(new ClockMemo<(UInt128, UInt128), ulong[]>(budget), new ClockMemo<(UInt128, UInt128), bool>(budget / 8))
    {
    }

    private PredicatePages(ClockMemo<(UInt128, UInt128), ulong[]> held, ClockMemo<(UInt128, UInt128), bool> wide)
    {
        _held = held;
        _wide = wide;
    }

    /// <summary>
    /// The bytes a handle keeps of its filters' pages whatever the registry of kept memory asks, an eighth more for the wide
    /// notes: with the handle's other floors, what forty handles read was all kept after two turns of the slow timer
    /// (2026-11-16).
    /// </summary>
    internal const long FloorBytes = 2L << 20;

    /// <summary>
    /// A handle's pages: with no budget of their own, they keep what its filters found, and the registry of kept memory
    /// takes back what they hold above <see cref="FloorBytes"/>.
    /// </summary>
    internal static PredicatePages Kept() =>
        new PredicatePages(ClockMemo<(UInt128, UInt128), ulong[]>.Kept(FloorBytes), ClockMemo<(UInt128, UInt128), bool>.Kept(FloorBytes / 8));

    /// <summary>Lets go of up to <paramref name="bytes"/> of the pages and notes above their floors, only what no question read since the timer's turn before when <paramref name="stale"/>.</summary>
    internal long LetGo(long bytes, bool stale)
    {
        long given = _held.LetGo(bytes, stale);
        return given + _wide.LetGo(Math.Max(0, bytes - given), stale);
    }

    /// <summary>Whether filter <paramref name="filter"/> kept rows in too much of the object <paramref name="uid"/> for its pages to spare a read.</summary>
    internal bool Wide(UInt128 uid, UInt128 filter) => _wide.TryGet((uid, filter), out _);

    /// <summary>
    /// The pages of filter <paramref name="filter"/> in the object <paramref name="uid"/> of <paramref name="granules"/>
    /// granules, a bit a granule, from the handle or the cache; null when neither holds them. In the call from the handle;
    /// from the cache, read asynchronously.
    /// </summary>
    internal ValueTask<ulong[]?> OfAsync(UInt128 uid, UInt128 filter, int granules, SynopsisCache? cache)
    {
        int words = (granules + 63) / 64;
        if (_held.TryGet((uid, filter), out ulong[]? held))
        {
            return new ValueTask<ulong[]?>(held.Length == words ? held : null);
        }

        return cache is null ? default : CachedAsync(uid, filter, words, cache);
    }

    /// <summary>The pages of filter <paramref name="filter"/> in the object <paramref name="uid"/>, <paramref name="words"/> words, from the cache; null when it does not hold them whole.</summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private static async ValueTask<ulong[]?> CachedAsync(UInt128 uid, UInt128 filter, int words, SynopsisCache cache)
    {
        if (await cache.ReadSealedAsync(NameOf(uid, filter), (words * sizeof(ulong)) + 16).ConfigureAwait(false) is not { } owner)
        {
            return null;
        }

        using (owner)
        {
            ReadOnlySpan<byte> bytes = owner.Buffer.Span;
            if (bytes.Length != (words * sizeof(ulong)) + 16 || XxHash128.HashToUInt128(bytes[..^16]) != Hash(bytes[^16..]))
            {
                cache.DropSealed(NameOf(uid, filter));
                return null;
            }

            ulong[] held = new ulong[words];
            for (int i = 0; i < words; i++)
            {
                held[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(i * sizeof(ulong))..]);
            }

            // Read from the disk cache, they stay there: none of them in memory beside it (Keep).
            return held;
        }
    }

    /// <summary>The bytes <paramref name="words"/> are counted at in the handle's budget.</summary>
    private static long Weight(ulong[] words) => ((long)words.Length * sizeof(ulong)) + PagesOverhead;

    /// <summary>
    /// Keeps <paramref name="kept"/>, a bit for each of the <paramref name="granules"/> granules of the object
    /// <paramref name="uid"/> where filter <paramref name="filter"/> kept a row, when they are half its granules or fewer; past
    /// them, notes the filter wide there unless <paramref name="byPlaces"/> says a second pass reads its rows by their places.
    /// </summary>
    internal void Keep(UInt128 uid, UInt128 filter, ulong[] kept, int granules, bool byPlaces, SynopsisCache? cache)
    {
        long held = 0;
        foreach (ulong word in kept)
        {
            held += BitOperations.PopCount(word);
        }

        if (held * 2 > granules)
        {
            if (!byPlaces)
            {
                _wide.Keep((uid, filter), true, WideBytes, out _);
            }

            return;
        }

        // In the session's disk cache when it has one, and then there alone: read from it again, a filter's pages cost a
        // question as much as kept in memory (2.24 against 2.24 ms over 4 objects), where kept nowhere it read every
        // object again (16 ms). In memory otherwise, within the handle's budget.
        if (cache is null)
        {
            _held.Keep((uid, filter), kept, Weight(kept), out _);
        }
        else
        {
            byte[] bytes = new byte[(kept.Length * sizeof(ulong)) + 16];
            for (int i = 0; i < kept.Length; i++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * sizeof(ulong)), kept[i]);
            }

            UInt128 hash = XxHash128.HashToUInt128(bytes.AsSpan(0, kept.Length * sizeof(ulong)));
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(kept.Length * sizeof(ulong)), (ulong)hash);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan((kept.Length * sizeof(ulong)) + 8), (ulong)(hash >> 64));
            cache.AdmitSealed(uid, NameOf(uid, filter), bytes);
        }
    }

    /// <summary>
    /// Marks in <paramref name="granules"/>, a bit a granule of <paramref name="granuleRows"/> rows, or a block, those that
    /// hold a row <paramref name="selection"/> keeps of the batch of <paramref name="rows"/> rows from row
    /// <paramref name="start"/> of its object, every row when it is empty; the granules newly marked.
    /// </summary>
    internal static int Note(ReadOnlySpan<ulong> selection, long start, int rows, long granuleRows, ulong[] granules)
    {
        int marked = 0;
        long end = start + rows;
        for (long first = start; first < end;)
        {
            long granule = first / granuleRows;
            long last = Math.Min(end, (granule + 1) * granuleRows);
            if ((ulong)granule < (ulong)granules.Length * 64 && Any(selection, (int)(first - start), (int)(last - start)))
            {
                ulong bit = 1UL << (int)(granule & 63);
                ref ulong word = ref granules[granule >> 6];
                marked += (word & bit) == 0 ? 1 : 0;
                word |= bit;
            }

            first = last;
        }

        return marked;
    }

    /// <summary>Whether <paramref name="selection"/> keeps a row of <c>[from, to)</c>, every row when it is empty.</summary>
    private static bool Any(ReadOnlySpan<ulong> selection, int from, int to)
    {
        if (selection.IsEmpty)
        {
            return to > from;
        }

        int word = from >> 6;
        int lastWord = (to - 1) >> 6;
        for (int w = word; w <= lastWord && w < selection.Length; w++)
        {
            ulong bits = selection[w];
            if (w == word)
            {
                bits &= ulong.MaxValue << (from & 63);
            }

            if (w == lastWord && (to & 63) != 0)
            {
                bits &= (1UL << (to & 63)) - 1;
            }

            if (bits != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static UInt128 Hash(ReadOnlySpan<byte> bytes) =>
        new UInt128(BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]), BinaryPrimitives.ReadUInt64LittleEndian(bytes));

    private static string NameOf(UInt128 uid, UInt128 filter) => string.Create(CultureInfo.InvariantCulture, $"{uid:x32}-{filter:x32}-granules");
}
