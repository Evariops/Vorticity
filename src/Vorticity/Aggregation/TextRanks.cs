using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Vorticity.Buffers;

namespace Vorticity.Aggregating;

/// <summary>Texts by position, as an order reads them.</summary>
internal interface ITexts
{
    /// <summary>Whether the text of <paramref name="position"/> is present, not a null.</summary>
    bool Present(int position);

    /// <summary>The bytes of <paramref name="position"/>'s text, in <paramref name="buffer"/>, of <see cref="TextRanks.Buffer"/> bytes, when they lie in no memory of their own.</summary>
    ReadOnlySpan<byte> Text(int position, Span<byte> buffer);
}

/// <summary>
/// The ranks of texts in their order, bytewise, which a radix sort of the positions takes as it takes integers
/// (<see cref="ColumnOrder.TryKeys(Span{ulong}, MemoryAccount, CancellationToken)"/>): equal texts of one rank, the nulls past
/// every text whichever the direction.
/// </summary>
/// <remarks>
/// <para>
/// A comparison of two texts reads two views, then two texts, each a miss: 200,000 urls compared seventeen times each took
/// half the time of a group by ordered by them. Here a run of positions is sorted by seven bytes of its texts, read once in a
/// pass no text of which waits on another, past the bytes all of them share; then each run of equal keys by the seven bytes
/// that follow, until its texts end or are few enough to compare.
/// </para>
/// <para>
/// A key's eighth byte says how many bytes its text had left, eight for more than seven, so that a text that ends comes before
/// those that go on, by a zero too, and that two texts of one key that both end are equal.
/// </para>
/// </remarks>
internal static class TextRanks
{
    /// <summary>The bytes of a buffer a text may be read into: an inline text's.</summary>
    internal const int Buffer = 16;

    /// <summary>The bytes of a text a key holds.</summary>
    private const int Width = 7;

    /// <summary>The positions a run holds at most for its texts to be compared rather than keyed.</summary>
    private const int Compared = 12;

    /// <summary>The positions a run holds at least for its keys to be sorted by radix.</summary>
    private const int Counted = 2_048;

    /// <summary>The bytes all the texts of a run share from which their keys are read again past them.</summary>
    private const int Shared = 4;

    /// <summary>Marks a position whose text is that of the position before it.</summary>
    private const int Tied = int.MinValue;

    /// <summary>
    /// The rank of the text of each position from 0 to the length of <paramref name="into"/>, <paramref name="descending"/> or
    /// not; false when <paramref name="account"/> does not grant the twenty bytes a position the sort takes.
    /// </summary>
    [SkipLocalsInit]
    internal static bool TryRank<TTexts>(TTexts texts, Span<ulong> into, bool descending, MemoryAccount account, CancellationToken cancellationToken)
        where TTexts : ITexts, allows ref struct
    {
        int count = into.Length;
        Block<int> positions = default;
        Block<int> spare = default;
        Block<ulong> keys = default;
        try
        {
            if (!Blocks.TryRent(account, count, out positions) || !Blocks.TryRent(account, count, out spare) || !Blocks.TryRent(account, count, out keys))
            {
                return false;
            }

            int present = 0;
            int none = count;
            for (int i = 0; i < count; i++)
            {
                positions[texts.Present(i) ? present++ : --none] = i;
            }

            // The ranks are written once the positions are in order: until then their room is the keys' second.
            Sorter<TTexts> sorter = new Sorter<TTexts>
            {
                Texts = texts,
                Positions = positions.AsSpan(0, present),
                Spare = spare.AsSpan(0, present),
                Keys = keys.AsSpan(0, present),
                SpareKeys = into[..present],
                Histograms = stackalloc int[8 * 256],
                One = stackalloc byte[Buffer],
                Other = stackalloc byte[Buffer],
                Token = cancellationToken,
            };
            sorter.Sort(0, present, 0);
            int rank = 0;
            for (int i = 0; i < present; i++)
            {
                int position = positions[i];
                rank = (position & Tied) != 0 ? rank : i;
                into[position & ~Tied] = (ulong)(descending ? present - 1 - rank : rank);
            }

            for (int i = present; i < count; i++)
            {
                into[positions[i]] = (ulong)present;
            }

            return true;
        }
        finally
        {
            Blocks.Return(account, positions);
            Blocks.Return(account, spare);
            Blocks.Return(account, keys);
        }
    }

    /// <summary>The next <see cref="Width"/> bytes of a text, the first the highest, zeros past its end, then how many it has left, 8 for more.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Key(ReadOnlySpan<byte> text)
    {
        if (text.Length > Width)
        {
            return (BinaryPrimitives.ReadUInt64BigEndian(text) & ~0xFFUL) | (Width + 1);
        }

        ulong key = 0;
        if (text.Length >= sizeof(uint))
        {
            // The first four and the last four, which overlap, each at its place.
            key = ((ulong)BinaryPrimitives.ReadUInt32BigEndian(text) << 32)
                | ((ulong)BinaryPrimitives.ReadUInt32BigEndian(text[^sizeof(uint)..]) << (8 * (sizeof(ulong) - text.Length)));
        }
        else
        {
            for (int i = 0; i < text.Length; i++)
            {
                key |= (ulong)text[i] << (56 - (8 * i));
            }
        }

        return key | (uint)text.Length;
    }

    /// <summary>The runs of positions left to sort, over the blocks of one ranking.</summary>
    private ref struct Sorter<TTexts>
        where TTexts : ITexts, allows ref struct
    {
        internal TTexts Texts;
        internal Span<int> Positions;
        internal Span<int> Spare;
        internal Span<ulong> Keys;
        internal Span<ulong> SpareKeys;
        internal Span<int> Histograms;

        // The bytes of two texts read at once that lie in no memory of their own.
        internal Span<byte> One;
        internal Span<byte> Other;
        internal CancellationToken Token;

        /// <summary>
        /// Sorts the <paramref name="count"/> positions from <paramref name="start"/>, whose texts share their first
        /// <paramref name="depth"/> bytes. The longest run a sort leaves tied is sorted in the same call, the others in a call
        /// each, of half the run at most: the calls nest no deeper than the count's bits.
        /// </summary>
        internal void Sort(int start, int count, int depth)
        {
            while (count > Compared)
            {
                Token.ThrowIfCancellationRequested();
                depth = Load(start, count, depth);
                Order(start, count);
                int end = start + count;
                int longest = 0;
                int longestAt = 0;
                for (int at = start; at < end;)
                {
                    ulong key = Keys[at];
                    int next = at + 1;
                    while (next < end && Keys[next] == key)
                    {
                        next++;
                    }

                    int tied = next - at;
                    if (tied > 1 && (key & 0xFF) <= Width)
                    {
                        for (int i = at + 1; i < next; i++)
                        {
                            Positions[i] |= Tied;
                        }
                    }
                    else if (tied > longest && tied > 1)
                    {
                        if (longest > 0)
                        {
                            Sort(longestAt, longest, depth + Width);
                        }

                        (longest, longestAt) = (tied, at);
                    }
                    else if (tied > 1)
                    {
                        Sort(at, tied, depth + Width);
                    }

                    at = next;
                }

                (start, count) = (longestAt, longest);
                depth += Width;
            }

            Compare(start, count, depth);
        }

        /// <summary>The keys of a run's texts, past the bytes they share from <paramref name="depth"/> on when those are several: the depth the keys start at.</summary>
        private readonly int Load(int start, int count, int depth)
        {
            ReadOnlySpan<int> positions = Positions.Slice(start, count);
            Span<ulong> keys = Keys.Slice(start, count);
            ReadOnlySpan<byte> shared = Texts.Text(positions[0], One)[depth..];
            for (int i = 0; i < positions.Length; i++)
            {
                ReadOnlySpan<byte> text = Texts.Text(positions[i], Other)[depth..];
                keys[i] = Key(text);
                shared = shared[..shared.CommonPrefixLength(text)];
            }

            if (shared.Length < TextRanks.Shared)
            {
                return depth;
            }

            depth += shared.Length;
            for (int i = 0; i < positions.Length; i++)
            {
                keys[i] = Key(Texts.Text(positions[i], Other)[depth..]);
            }

            return depth;
        }

        /// <summary>Puts a run's positions in the order of their keys: a radix pass for each byte the keys differ in, or, of a short run, a sort of the pairs.</summary>
        private readonly void Order(int start, int count)
        {
            Span<ulong> keys = Keys.Slice(start, count);
            Span<int> positions = Positions.Slice(start, count);
            if (count < Counted)
            {
                keys.Sort(positions);
                return;
            }

            ulong first = keys[0];
            ulong differ = 0;
            foreach (ulong key in keys)
            {
                differ |= key ^ first;
            }

            Span<ulong> spareKeys = SpareKeys.Slice(start, count);
            Span<int> spare = Spare.Slice(start, count);
            Span<int> histograms = Histograms;
            histograms.Clear();
            foreach (ulong key in keys)
            {
                for (int d = 0; d < 8; d++)
                {
                    histograms[(d << 8) + (int)((key >> (8 * d)) & 0xFF)]++;
                }
            }

            bool moved = false;
            for (int d = 0; d < 8; d++)
            {
                int shift = 8 * d;
                if (((differ >> shift) & 0xFF) == 0)
                {
                    continue;
                }

                Span<int> histogram = histograms.Slice(d << 8, 256);
                int placed = 0;
                for (int b = 0; b < 256; b++)
                {
                    (histogram[b], placed) = (placed, placed + histogram[b]);
                }

                Span<ulong> from = moved ? spareKeys : keys;
                Span<int> fromPositions = moved ? spare : positions;
                Span<ulong> to = moved ? keys : spareKeys;
                Span<int> toPositions = moved ? positions : spare;
                for (int i = 0; i < from.Length; i++)
                {
                    ulong key = from[i];
                    int at = histogram[(int)((key >> shift) & 0xFF)]++;
                    to[at] = key;
                    toPositions[at] = fromPositions[i];
                }

                moved = !moved;
            }

            if (moved)
            {
                spareKeys.CopyTo(keys);
                spare.CopyTo(positions);
            }
        }

        /// <summary>Inserts each position of a short run where its text goes, past <paramref name="depth"/>, one whose text is there already after it and marked.</summary>
        private readonly void Compare(int start, int count, int depth)
        {
            Span<int> run = Positions.Slice(start, count);
            for (int i = 1; i < run.Length; i++)
            {
                int position = run[i];
                ReadOnlySpan<byte> text = Texts.Text(position, One)[depth..];
                int at = i;
                while (at > 0)
                {
                    int order = Texts.Text(run[at - 1] & ~Tied, Other)[depth..].SequenceCompareTo(text);
                    if (order <= 0)
                    {
                        position |= order == 0 ? Tied : 0;
                        break;
                    }

                    run[at] = run[at - 1];
                    at--;
                }

                run[at] = position;
            }
        }
    }
}
