using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Compressed;
using Vorticity.Buffers;

namespace Vorticity.Writing;

/// <summary>
/// A text column's OnPair encoding: a dictionary of at most 4 096 tokens of one to sixteen bytes --
/// the 256 single bytes and the adjacent pairs a sample of the column repeats -- and each row spelt
/// by the longest tokens that begin it, one twelve-bit code each. Built while choosing, as FSST's
/// plan is, since deciding that it pays means encoding the column.
/// </summary>
/// <remarks>
/// The training is the reference's: a scan of a random sixth of the column's bytes, each row cut
/// into its longest known tokens, where an adjacent pair seen often enough becomes a token of its
/// own, the bar rising and falling so that the dictionary fills as the scan budget runs out; the
/// tokens are then sorted by their bytes and numbered in that order. The sample is drawn by a
/// seeded generator of this library's own, so the bytes are the same from one run to the next,
/// though not the reference's: any dictionary holding the 256 single bytes decodes.
/// <para>
/// Every table is rented and handed back: the matcher's slots, the pair counts, the dictionary and
/// the code stream, so that a column priced and turned down leaves nothing behind.
/// </para>
/// </remarks>
internal sealed class OnPairPlan
{
    /// <summary>The longest token, in bytes; a reader copies this many from each token's start.</summary>
    internal const int MaxTokenSize = 16;

    /// <summary>The codes' width: 2^12 tokens, the reference's default dictionary.</summary>
    private const int DictionaryBits = 12;

    /// <summary>The share of the column's bytes the training scans.</summary>
    private const double SampleFraction = 0.15;

    private Block<byte> _dictionary;
    private Block<int> _dictionaryOffsets;
    private Block<ushort> _codes;
    private Block<int> _codeOffsets;
    private Block<int> _lengths;

    private OnPairPlan(
        Block<byte> dictionary, int dictionaryBytes, Block<int> dictionaryOffsets, int tokens, Block<ushort> codes, int codeCount,
        Block<int> codeOffsets, Block<int> lengths, int rows, long encodedSize)
    {
        _dictionary = dictionary;
        DictionaryBytes = dictionaryBytes;
        _dictionaryOffsets = dictionaryOffsets;
        Tokens = tokens;
        _codes = codes;
        CodeCount = codeCount;
        _codeOffsets = codeOffsets;
        _lengths = lengths;
        Rows = rows;
        EncodedSize = encodedSize;
    }

    /// <summary>The dictionary's tokens.</summary>
    internal int Tokens { get; }

    /// <summary>The dictionary's bytes, its trailing read padding included.</summary>
    internal int DictionaryBytes { get; }

    /// <summary>The codes of every row, end to end.</summary>
    internal int CodeCount { get; }

    /// <summary>The chunk's rows.</summary>
    internal int Rows { get; }

    /// <summary>The bytes this encoding will occupy, its dictionary and children included.</summary>
    internal long EncodedSize { get; }

    /// <summary>The tokens end to end, then zeros to sixteen bytes past the last token's start.</summary>
    internal ReadOnlySpan<byte> Dictionary => _dictionary.AsSpan(0, DictionaryBytes);

    /// <summary>Where each token starts, and the end of the last: <see cref="Tokens"/> + 1 entries.</summary>
    internal ReadOnlySpan<int> DictionaryOffsets => _dictionaryOffsets.AsSpan(0, Tokens + 1);

    /// <summary>The code stream.</summary>
    internal ReadOnlySpan<ushort> Codes => _codes.AsSpan(0, CodeCount);

    /// <summary>Where each row's codes begin, and the end of the last: <see cref="Rows"/> + 1 entries.</summary>
    internal ReadOnlySpan<int> CodeOffsets => _codeOffsets.AsSpan(0, Rows + 1);

    /// <summary>Each row's decoded length, zero for a null row.</summary>
    internal ReadOnlySpan<int> Lengths => _lengths.AsSpan(0, Rows);

    /// <summary>Hands every block back, once; the plan is spent.</summary>
    internal void Release()
    {
        Blocks.Return(_dictionary);
        Blocks.Return(_dictionaryOffsets);
        Blocks.Return(_codes);
        Blocks.Return(_codeOffsets);
        Blocks.Return(_lengths);
        _dictionary = default;
        _dictionaryOffsets = default;
        _codes = default;
        _codeOffsets = default;
        _lengths = default;
    }

    /// <summary>
    /// Trains a dictionary on the column and encodes it, or returns null when the encoding does not
    /// come in under <paramref name="sizeCeiling"/>. The training's own sample is encoded first and
    /// its size scaled to the column: a column that would miss the ceiling by a twentieth is turned
    /// down on that, before the pass over every row.
    /// </summary>
    internal static OnPairPlan? TryBuild(CanonicalArena arena, int nodeIndex, long sizeCeiling)
    {
        CanonicalNode node = arena.GetNode(nodeIndex);
        int rows = node.Length;

        // Each row costs a code offset and a length of a byte at least: a floor, not an estimate.
        if (sizeCeiling <= 0 || rows == 0 || (2L * rows) + 1 > sizeCeiling)
        {
            return null;
        }

        ValidityReader valid = ValidityReader.Of(arena, node.Validity);
        Block<int> lengths = Blocks.Rent<int>(rows);
        long plain = ViewHeap.Lengths(node, valid, lengths);
        if (plain == 0 || plain > int.MaxValue - ViewHeap.Slack)
        {
            Blocks.Return(lengths);
            return null;
        }

        int total = (int)plain;
        Block<byte> heap = Blocks.Rent<byte>(total + ViewHeap.Slack);
        Block<int> starts = Blocks.Rent<int>(rows);
        Trainer? trainer = null;
        Block<ushort> codes = default;
        Block<int> codeOffsets = default;
        bool kept = false;
        try
        {
            ViewHeap.Gather(node, lengths, heap, starts);
            trainer = Trainer.Rent();
            int sampled = trainer.Train(heap, starts, lengths, total, out int sampleCodes);

            // The sample's codes, scaled to the column's bytes: a bound it has to clear with room.
            int width = CodeWidth(trainer.Tokens);
            long fixedBytes = FixedBytes(trainer, rows, lengths);
            if (sampled > 0 && sizeCeiling < long.MaxValue / 2)
            {
                long estimated = fixedBytes + ((long)sampleCodes * total / sampled * width / 8);
                if (estimated > sizeCeiling + (sizeCeiling / 20))
                {
                    return null;
                }
            }

            codes = Blocks.Rent<ushort>(total);
            codeOffsets = Blocks.Rent<int>(rows + 1);

            // The codes the ceiling leaves room for; a pin's ceiling leaves room for any.
            long room = sizeCeiling - fixedBytes;
            long budget = room > long.MaxValue / 8 ? long.MaxValue : room * 8 / width;
            int count = trainer.Parse(heap, starts, lengths, codes, codeOffsets, budget);
            if (count < 0)
            {
                return null;
            }

            long encoded = fixedBytes + (((long)count * width) + 7) / 8 + FsstPlan.RowTableBytes(rows + 1, count);
            if (encoded > sizeCeiling)
            {
                return null;
            }

            (Block<byte> dictionary, int dictionaryBytes, Block<int> dictionaryOffsets) = trainer.TakeDictionary();
            OnPairPlan plan = new OnPairPlan(
                dictionary, dictionaryBytes, dictionaryOffsets, trainer.Tokens, codes, count, codeOffsets, lengths, rows, encoded);
            kept = true;
            return plan;
        }
        finally
        {
            trainer?.Recycle();
            if (!kept)
            {
                Blocks.Return(codes);
                Blocks.Return(codeOffsets);
                Blocks.Return(lengths);
            }

            Blocks.Return(starts);
            Blocks.Return(heap);
        }
    }

    /// <summary>The bits a code takes for a dictionary of <paramref name="tokens"/>.</summary>
    private static int CodeWidth(int tokens) => Math.Max(1, 32 - BitOperations.LeadingZeroCount((uint)Math.Max(tokens - 1, 1)));

    /// <summary>What the encoding costs besides its codes and code offsets: the dictionary, its offsets, the lengths.</summary>
    private static long FixedBytes(Trainer trainer, int rows, ReadOnlySpan<int> lengths) =>
        trainer.PaddedBytes
        + FsstPlan.RowTableBytes(trainer.Tokens + 1, trainer.PaddedBytes)
        + FsstPlan.RowTableBytes(rows, FsstPlan.MaxOf(lengths));

    /// <summary>
    /// The training and the parse, over tables rented once and kept by the writer's thread between
    /// columns: the matcher's slots, the pair counts, the dictionary being built.
    /// </summary>
    private sealed class Trainer
    {
        private const int Capacity = 1 << DictionaryBits;

        /// <summary>Slots of the token table, four to a token so that a probe almost always ends on its first.</summary>
        private const int TokenSlots = 1 << TokenBits;

        /// <inheritdoc cref="TokenSlots"/>
        private const int TokenBits = DictionaryBits + 2;

        /// <summary>Slots of the pair table: the reference's cap of eight pairs a token, at half load.</summary>
        private const int PairSlots = Capacity * 16;

        /// <summary>The bits that index the lengths four bytes open (<see cref="_fourLengths"/>): four entries a token.</summary>
        private const int FourBits = DictionaryBits + 2;

        /// <summary>The bits that index the lengths eight bytes open (<see cref="_eightLengths"/>), which few tokens reach: two entries a token.</summary>
        private const int EightBits = DictionaryBits + 1;

        // The token table: open addressing over a token's bytes.
        private readonly Token[] _slots = new Token[TokenSlots];

        // The pair counts: a pair of codes, and how often the scan met it, saturating at 255.
        private readonly uint[] _pairKey = new uint[PairSlots];
        private readonly byte[] _pairCount = new byte[PairSlots];

        // The dictionary, in the order its tokens were found.
        private readonly byte[] _bytes = new byte[(Capacity * MaxTokenSize) + MaxTokenSize];
        private readonly int[] _offsets = new int[Capacity + 1];
        private readonly int[] _order = new int[Capacity];

        private int _tokens;
        private int _pairs;
        private int _paddedBytes;

        // The lengths of the tokens that two bytes open, a bit a length, the bit of a length its less one; then those of the
        // tokens of four bytes or more by a hash of their first four, of eight or more by their first eight, and of twelve or
        // more by their first twelve. A match probes the lengths all four leave: 1.2 of them in lines of log text, where the
        // first three left 1.8, the long tokens that open on the same words parting only past their eighth byte.
        private readonly ushort[] _pairLengths = new ushort[1 << 16];
        private readonly ushort[] _fourLengths = new ushort[1 << FourBits];
        private readonly ushort[] _eightLengths = new ushort[1 << EightBits];
        private readonly ushort[] _twelveLengths = new ushort[1 << EightBits];

        // The slots taken, a token each, which are all a clearing visits: the tables cleared whole, over half a megabyte, at each
        // column and each sort cost a short column more than its tokens.
        private readonly ushort[] _taken = new ushort[Capacity];
        private int _takenCount;

        // The sorted order's keys: each token's first eight bytes, the first the highest.
        private readonly ulong[] _keys = new ulong[Capacity];

        /// <summary>The tokens the dictionary holds.</summary>
        internal int Tokens => _tokens;

        /// <summary>The sorted dictionary's bytes, its read padding included.</summary>
        internal int PaddedBytes => _paddedBytes;

        internal static Trainer Rent()
        {
            Trainer trainer = SpareSlots<Trainer>.Take() ?? new Trainer();
            trainer.Reset();
            return trainer;
        }

        /// <summary>Keeps the trainer for the next column on any thread.</summary>
        /// <remarks>
        /// Its tables are most of a megabyte, and pricing OnPair trains once per text chunk FSST could
        /// take, whether OnPair wins or not: trainers are kept for the columns a chunk writes at once,
        /// as FSST keeps its tables.
        /// </remarks>
        internal void Recycle() => SpareSlots<Trainer>.Give(this);

        /// <summary>Empties the matcher: each token's slot, and the lengths its first bytes open.</summary>
        private void ClearMatcher()
        {
            foreach (ushort slot in _taken.AsSpan(0, _takenCount))
            {
                ref Token token = ref _slots[slot];
                _pairLengths[(ushort)token.Low] = 0;
                _fourLengths[FourSlot((uint)token.Low)] = 0;
                _eightLengths[EightSlot(token.Low)] = 0;
                _twelveLengths[TwelveSlot(token.Low, (uint)token.High)] = 0;
                token = default;
            }

            _takenCount = 0;
        }

        private void Reset()
        {
            Array.Clear(_pairCount);
            ClearMatcher();
            _pairs = 0;
            _tokens = 0;
            _offsets[0] = 0;
            for (int b = 0; b < 256; b++)
            {
                _bytes[b] = (byte)b;
                _offsets[b + 1] = b + 1;
                Insert((ulong)b, 0, 1, (ushort)b);
            }

            _tokens = 256;
        }

        /// <summary>
        /// Builds the dictionary from a sample of the rows and sorts it, returning the sample's bytes
        /// and, through <paramref name="sampleCodes"/>, the codes it takes under the final dictionary.
        /// </summary>
        internal int Train(Block<byte> heap, ReadOnlySpan<int> starts, ReadOnlySpan<int> lengths, int total, out int sampleCodes)
        {
            int rows = starts.Length;
            long budget = (long)(total * SampleFraction);
            Block<int> order = Blocks.Rent<int>(rows);
            try
            {
                int selected = SampleOrder(order, lengths, budget);
                Discover(heap, starts, lengths, order.AsSpan(0, selected), budget);
                Sort();

                // The sample again, under the sorted dictionary: what the column's codes are scaled from.
                Matcher matcher = new Matcher(this);
                int sampled = 0;
                sampleCodes = 0;
                for (int i = 0; i < selected && sampled <= budget; i++)
                {
                    int row = order[i];
                    sampled += lengths[row];
                    sampleCodes += CountCodes(in matcher, ref Unsafe.Add(ref heap.GetReference(), starts[row]), lengths[row]);
                }

                return sampled;
            }
            finally
            {
                Blocks.Return(order);
            }
        }

        /// <summary>
        /// Encodes every row, returning the codes written, or -1 once they pass <paramref name="budget"/>.
        /// </summary>
        /// <remarks>
        /// A match is a chain of loads, each at an address the one before gave, and where the next match begins is its last
        /// answer: one row after another, the processor waits on one chain. The rows are cut in two halves encoded a match
        /// each in turn, two chains it follows at once, the second's codes then closed up behind the first's.
        /// </remarks>
        internal int Parse(Block<byte> heap, ReadOnlySpan<int> starts, ReadOnlySpan<int> lengths, Span<ushort> codes, Span<int> offsets, long budget)
        {
            int rows = starts.Length;
            int total = rows == 0 ? 0 : starts[rows - 1] + lengths[rows - 1];
            if (total > codes.Length || heap.Length < total + MaxTokenSize)
            {
                throw new ArgumentException("The codes, or the heap's slack, cannot hold the rows'.", nameof(codes));
            }

            lengths = lengths[..rows];
            offsets = offsets[..(rows + 1)];
            offsets[0] = 0;

            // The half of the bytes, at a row: where each half's bytes begin, its codes do, one a byte at most.
            int middle = Middle(starts, total);
            int from = middle < rows ? starts[middle] : total;
            Cursor first = new Cursor(0, middle, 0, 0);
            Cursor second = new Cursor(middle, rows, from, from);
            Matcher matcher = new Matcher(this);
            ref byte bytes = ref heap.GetReference();
            ref ushort into = ref MemoryMarshal.GetReference(codes);
            bool both = Settle(ref first, lengths, offsets) & Settle(ref second, lengths, offsets);
            while (both)
            {
                int match = Longest(in matcher, ref Unsafe.Add(ref bytes, first.At), first.Left, out ushort code);
                int other = Longest(in matcher, ref Unsafe.Add(ref bytes, second.At), second.Left, out ushort otherCode);
                Unsafe.Add(ref into, first.Into++) = code;
                Unsafe.Add(ref into, second.Into++) = otherCode;
                first.At += match;
                second.At += other;
                first.Left -= match;
                second.Left -= other;
                if (first.Left == 0 || second.Left == 0)
                {
                    both = Settle(ref first, lengths, offsets) & Settle(ref second, lengths, offsets)
                        && first.Into + (long)(second.Into - from) <= budget;
                }
            }

            ref Cursor last = ref first.Left > 0 ? ref first : ref second;
            while (last.Left > 0 && first.Into + (long)(second.Into - from) <= budget)
            {
                do
                {
                    int match = Longest(in matcher, ref Unsafe.Add(ref bytes, last.At), last.Left, out ushort code);
                    Unsafe.Add(ref into, last.Into++) = code;
                    last.At += match;
                    last.Left -= match;
                }
                while (last.Left > 0);
                Settle(ref last, lengths, offsets);
            }

            int behind = second.Into - from;
            if (first.Into + (long)behind > budget)
            {
                return -1;
            }

            codes.Slice(from, behind).CopyTo(codes[first.Into..]);
            int shift = from - first.Into;
            foreach (ref int offset in offsets[(middle + 1)..])
            {
                offset -= shift;
            }

            return first.Into + behind;
        }

        /// <summary>The first row at or past half of <paramref name="total"/> bytes.</summary>
        private static int Middle(ReadOnlySpan<int> starts, int total)
        {
            int low = 0;
            int high = starts.Length;
            while (low < high)
            {
                int at = (low + high) >>> 1;
                if (starts[at] < total / 2)
                {
                    low = at + 1;
                }
                else
                {
                    high = at;
                }
            }

            return low;
        }

        /// <summary>
        /// Where a run of rows <see cref="Parse"/> encodes is: the row it is in, the run's end, the byte its next match begins at,
        /// where its next code goes, and the row's bytes left.
        /// </summary>
        private struct Cursor(int row, int end, int at, int into)
        {
            internal int Row = row - 1;
            internal readonly int End = end;
            internal int At = at;
            internal int Into = into;
            internal int Left;
        }

        /// <summary>
        /// Moves <paramref name="cursor"/>, its row encoded, to its run's next row that holds a byte, noting where each row it
        /// leaves ends; false past the last. The rows lie end to end: the next begins where the last ended.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Settle(ref Cursor cursor, ReadOnlySpan<int> lengths, Span<int> offsets)
        {
            while (cursor.Left == 0 && cursor.Row < cursor.End)
            {
                offsets[cursor.Row + 1] = cursor.Into;
                cursor.Row++;
                cursor.Left = cursor.Row < cursor.End ? lengths[cursor.Row] : 0;
            }

            return cursor.Left > 0;
        }

        /// <summary>The sorted dictionary's blocks, handed to the plan.</summary>
        internal (Block<byte> Bytes, int Length, Block<int> Offsets) TakeDictionary()
        {
            Block<byte> bytes = Blocks.Rent<byte>(_paddedBytes);
            Block<int> offsets = Blocks.Rent<int>(_tokens + 1);
            _bytes.AsSpan(0, _paddedBytes).CopyTo(bytes);
            _offsets.AsSpan(0, _tokens + 1).CopyTo(offsets);
            return (bytes, _paddedBytes, offsets);
        }

        /// <summary>
        /// The rows the training scans, in the order it scans them: a partial shuffle of every row,
        /// three tenths of them and a thousand more, doubled until their bytes pass the budget.
        /// </summary>
        private static int SampleOrder(Span<int> order, ReadOnlySpan<int> lengths, long budget)
        {
            int rows = order.Length;
            for (int i = 0; i < rows; i++)
            {
                order[i] = i;
            }

            ulong state = 42;
            int shuffled = 0;
            int wanted = (int)Math.Min(rows, (long)(Math.Min(SampleFraction * 2, 1.0) * rows) + 1024);
            long bytes = 0;
            while (true)
            {
                for (; shuffled < wanted; shuffled++)
                {
                    int pick = shuffled + (int)(Next(ref state) % (ulong)(rows - shuffled));
                    (order[shuffled], order[pick]) = (order[pick], order[shuffled]);
                    bytes += lengths[order[shuffled]];
                }

                if (bytes > budget || wanted == rows)
                {
                    return wanted;
                }

                wanted = (int)Math.Min(rows, (long)wanted * 2);
            }
        }

        private static ulong Next(ref ulong state)
        {
            ulong z = state += 0x9E37_79B9_7F4A_7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EBUL;
            return z ^ (z >> 31);
        }

        /// <summary>
        /// The reference's scan: each sampled row cut into its longest tokens, a pair of adjacent
        /// tokens counted, and a pair counted as often as the bar becomes a token of its own, which
        /// the scan then carries on from as one token.
        /// </summary>
        private void Discover(Block<byte> heap, ReadOnlySpan<int> starts, ReadOnlySpan<int> lengths, ReadOnlySpan<int> order, long budget)
        {
            Threshold bar = new Threshold(Capacity - 256, budget);
            ref byte bytes = ref heap.GetReference();
            Matcher matcher = new Matcher(this);
            foreach (int row in order)
            {
                int at = starts[row];
                int end = at + lengths[row];
                if (at == end)
                {
                    continue;
                }

                int previousLength = Longest(in matcher, ref Unsafe.Add(ref bytes, at), end - at, out ushort previous);
                bar.Scanned(previousLength);
                if (bar.Exhausted)
                {
                    return;
                }

                int position = at + previousLength;
                while (position < end)
                {
                    int currentLength = Longest(in matcher, ref Unsafe.Add(ref bytes, position), end - position, out ushort current);
                    bar.Scanned(currentLength);
                    if (bar.Exhausted)
                    {
                        return;
                    }

                    int pairLength = previousLength + currentLength;
                    if (pairLength <= MaxTokenSize)
                    {
                        uint key = ((uint)previous << 16) | current;
                        if (Count(key) >= bar.Value)
                        {
                            ushort code = Add(heap.AsSpan(position - previousLength, pairLength));
                            if (_tokens == Capacity)
                            {
                                return;
                            }

                            bar.Created();
                            Forget(key);
                            previous = code;
                            previousLength = pairLength;
                            position += currentLength;
                            continue;
                        }
                    }

                    previous = current;
                    previousLength = currentLength;
                    position += currentLength;
                }
            }
        }

        /// <summary>Appends a token found by the scan and makes it matchable, returning its code.</summary>
        private ushort Add(ReadOnlySpan<byte> token)
        {
            ushort code = (ushort)_tokens;
            int start = _offsets[_tokens];
            token.CopyTo(_bytes.AsSpan(start));
            _offsets[_tokens + 1] = start + token.Length;
            _tokens++;
            (ulong low, ulong high) = Words(token);
            Insert(low, high, token.Length, code);
            return code;
        }

        /// <summary>
        /// Sorts the tokens by their bytes, renumbers them in that order, pads the dictionary for
        /// its readers and rebuilds the matcher over the new numbers.
        /// </summary>
        private void Sort()
        {
            int tokens = _tokens;
            Span<int> order = _order.AsSpan(0, tokens);
            Span<ulong> keys = _keys.AsSpan(0, tokens);
            for (int i = 0; i < tokens; i++)
            {
                // A token is read past its end, which the dictionary's own slack keeps in bounds, and the bytes past it cleared.
                int from = _offsets[i];
                int length = _offsets[i + 1] - from;
                ulong first = BinaryPrimitives.ReadUInt64BigEndian(_bytes.AsSpan(from));
                keys[i] = length >= sizeof(ulong) ? first : first & (ulong.MaxValue << (8 * (sizeof(ulong) - length)));
                order[i] = i;
            }

            // By their first eight bytes as one number, then, among tokens that share them, by their bytes whole: a comparison of
            // two spans for each step of the sort was a twentieth of a text column's writing.
            keys.Sort(order);
            for (int i = 0; i < tokens;)
            {
                int end = i + 1;
                while (end < tokens && keys[end] == keys[i])
                {
                    end++;
                }

                if (end - i > 1)
                {
                    order[i..end].Sort(new ByBytes(_bytes, _offsets));
                }

                i = end;
            }

            // Laid out afresh in sorted order; the old layout is read through a copy.
            int used = _offsets[tokens];
            Block<byte> old = Blocks.Rent<byte>(used);
            Block<int> oldOffsets = Blocks.Rent<int>(tokens + 1);
            try
            {
                _bytes.AsSpan(0, used).CopyTo(old);
                _offsets.AsSpan(0, tokens + 1).CopyTo(oldOffsets);
                ClearMatcher();
                int at = 0;
                for (int i = 0; i < tokens; i++)
                {
                    int from = oldOffsets[order[i]];
                    int length = oldOffsets[order[i] + 1] - from;
                    ReadOnlySpan<byte> token = old.AsSpan(from, length);
                    token.CopyTo(_bytes.AsSpan(at));
                    _offsets[i] = at;
                    at += length;
                    (ulong low, ulong high) = Words(token);
                    Insert(low, high, length, (ushort)i);
                }

                _offsets[tokens] = at;

                // A reader copies sixteen bytes from every token's start, the last one's included.
                int padded = Math.Max(at, _offsets[tokens - 1] + MaxTokenSize);
                _bytes.AsSpan(at, padded - at).Clear();
                _paddedBytes = padded;
            }
            finally
            {
                Blocks.Return(old);
                Blocks.Return(oldOffsets);
            }
        }

        /// <summary>The codes a row takes under the current dictionary, without writing them.</summary>
        private static int CountCodes(in Matcher matcher, ref byte at, int left)
        {
            int count = 0;
            while (left > 0)
            {
                int match = Longest(in matcher, ref at, left, out _);
                at = ref Unsafe.Add(ref at, match);
                left -= match;
                count++;
            }

            return count;
        }

        // -------------------------------------------------------------------- the token table

        /// <summary>A token as the matcher holds it: its bytes as two little-endian words, zero past its length, its length, zero for an empty slot, and its code.</summary>
        private struct Token
        {
            internal ulong Low;
            internal ulong High;
            internal ushort Length;
            internal ushort Code;
        }

        /// <summary>Where the matcher's tables begin, for a loop to read them without going through the trainer at each match.</summary>
        private readonly ref struct Matcher(Trainer trainer)
        {
            internal readonly ref ushort Pairs = ref MemoryMarshal.GetArrayDataReference(trainer._pairLengths);
            internal readonly ref ushort Fours = ref MemoryMarshal.GetArrayDataReference(trainer._fourLengths);
            internal readonly ref ushort Eights = ref MemoryMarshal.GetArrayDataReference(trainer._eightLengths);
            internal readonly ref ushort Twelves = ref MemoryMarshal.GetArrayDataReference(trainer._twelveLengths);
            internal readonly ref Token Slots = ref MemoryMarshal.GetArrayDataReference(trainer._slots);
        }

        /// <summary>The bits of the lengths a token of <c>i + 1</c> bytes keeps of its first word, then of its second.</summary>
        private static ReadOnlySpan<ulong> Masks =>
        [
            0xFF, 0xFFFF, 0xFF_FFFF, 0xFFFF_FFFF, 0xFF_FFFF_FFFF, 0xFFFF_FFFF_FFFF, 0xFF_FFFF_FFFF_FFFF, ulong.MaxValue,
            ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue,
            0, 0, 0, 0, 0, 0, 0, 0,
            0xFF, 0xFFFF, 0xFF_FFFF, 0xFFFF_FFFF, 0xFF_FFFF_FFFF, 0xFFFF_FFFF_FFFF, 0xFF_FFFF_FFFF_FFFF, ulong.MaxValue,
        ];

        /// <summary>
        /// The longest token the <paramref name="remaining"/> bytes at <paramref name="start"/>, one at least, begin with, and its
        /// code. Every single byte is a token, so there always is one.
        /// </summary>
        /// <remarks>
        /// Sixteen bytes are read whatever remains, which the heap's slack keeps in bounds, and each probe masks them to the
        /// length it asks about, so the bytes past the row never count: a length past what remains is not asked about.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Longest(in Matcher matcher, ref byte start, int remaining, out ushort code)
        {
            ulong low = Unsafe.ReadUnaligned<ulong>(ref start);
            ulong high = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref start, 8));

            // The lengths of the tokens these two bytes open; of those past three bytes, the ones these four do; past seven, the
            // ones these eight do; past eleven, the ones these twelve do. All read whatever the others left: whether a match
            // takes them falls as its bytes do, and a branch guessed wrong costs more than the loads.
            uint lengths = Unsafe.Add(ref matcher.Pairs, (nint)(ushort)low);
            lengths &= 0b111u | Unsafe.Add(ref matcher.Fours, FourSlot((uint)low));
            lengths &= 0b111_1111u | Unsafe.Add(ref matcher.Eights, EightSlot(low));
            lengths &= 0b111_1111_1111u | Unsafe.Add(ref matcher.Twelves, TwelveSlot(low, (uint)high));
            lengths = (lengths | 1) & ((1u << Math.Min(remaining, MaxTokenSize)) - 1);
            ref ulong masks = ref MemoryMarshal.GetReference(Masks);
            while (true)
            {
                int less = BitOperations.Log2(lengths);
                ulong l = low & Unsafe.Add(ref masks, less);
                ulong h = high & Unsafe.Add(ref masks, less + MaxTokenSize);
                int slot = Slot(l, h);
                while (true)
                {
                    ref Token token = ref Unsafe.Add(ref matcher.Slots, slot);
                    if (token.Length == less + 1 && token.Low == l && token.High == h)
                    {
                        code = token.Code;
                        return less + 1;
                    }

                    if (token.Length == 0)
                    {
                        break;
                    }

                    slot = (slot + 1) & (TokenSlots - 1);
                }

                lengths ^= 1u << less;
            }
        }

        private static (ulong Low, ulong High) Words(ReadOnlySpan<byte> token)
        {
            Span<byte> buffer = stackalloc byte[MaxTokenSize];
            buffer.Clear();
            token.CopyTo(buffer);
            return (BinaryPrimitives.ReadUInt64LittleEndian(buffer), BinaryPrimitives.ReadUInt64LittleEndian(buffer[8..]));
        }

        /// <summary>
        /// A token's home: the high bits of a product of each of its words, which every one of its bytes reaches. Low bits would
        /// not do: a word's last two bytes reach none below the forty-eighth, and the tokens that differ there alone, a frequent
        /// word's endings, would fall on one home.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Slot(ulong low, ulong high) =>
            (int)(((low * 0x9E37_79B9_7F4A_7C15UL) ^ (high * 0xC2B2_AE3D_27D4_EB4FUL)) >> (64 - TokenBits));

        /// <summary>Where four bytes' lengths are: the high bits of a product, which every one of the bytes reaches.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint FourSlot(uint four) => (nint)((four * 0x9E37_79B1u) >> (32 - FourBits));

        /// <summary>Where eight bytes' lengths are.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint EightSlot(ulong eight) => (nint)((eight * 0x9E37_79B9_7F4A_7C15UL) >> (64 - EightBits));

        /// <summary>Where twelve bytes' lengths are.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint TwelveSlot(ulong eight, uint four) =>
            (nint)(((eight * 0x9E37_79B9_7F4A_7C15UL) ^ (four * 0xC2B2_AE3D_27D4_EB4FUL)) >> (64 - EightBits));

        /// <summary>Makes a token matchable, a token of the same bytes already there taking the new code.</summary>
        private void Insert(ulong low, ulong high, int length, ushort code)
        {
            int slot = Slot(low, high);
            while (_slots[slot] is { Length: not 0 } taken && !(taken.Length == length && taken.Low == low && taken.High == high))
            {
                slot = (slot + 1) & (TokenSlots - 1);
            }

            if (_slots[slot].Length == 0)
            {
                _taken[_takenCount++] = (ushort)slot;
            }

            _slots[slot] = new Token { Low = low, High = high, Length = (ushort)length, Code = code };
            if (length == 1)
            {
                return;
            }

            ushort bit = (ushort)(1 << (length - 1));
            _pairLengths[(ushort)low] |= bit;
            if (length >= sizeof(uint))
            {
                _fourLengths[FourSlot((uint)low)] |= bit;
            }

            if (length >= sizeof(ulong))
            {
                _eightLengths[EightSlot(low)] |= bit;
            }

            if (length >= sizeof(ulong) + sizeof(uint))
            {
                _twelveLengths[TwelveSlot(low, (uint)high)] |= bit;
            }
        }

        // -------------------------------------------------------------------- the pair counts

        /// <summary>Counts one more sighting of a pair, returning how often it has been seen.</summary>
        /// <remarks>
        /// The table is not grown: once three quarters full, a pair it has not seen is counted once
        /// and not kept. A sample in random order meets the frequent pairs early, which are the
        /// ones that become tokens, and the table's memory stays what it is.
        /// </remarks>
        private int Count(uint key)
        {
            int slot = PairSlot(key);
            while (_pairCount[slot] != 0)
            {
                if (_pairKey[slot] == key)
                {
                    if (_pairCount[slot] < byte.MaxValue)
                    {
                        _pairCount[slot]++;
                    }

                    return _pairCount[slot];
                }

                slot = (slot + 1) & (PairSlots - 1);
            }

            if (_pairs < PairSlots / 4 * 3)
            {
                _pairKey[slot] = key;
                _pairCount[slot] = 1;
                _pairs++;
            }

            return 1;
        }

        /// <summary>Drops a pair that became a token, shifting back the pairs its slot displaced.</summary>
        private void Forget(uint key)
        {
            int slot = PairSlot(key);
            while (_pairCount[slot] != 0 && _pairKey[slot] != key)
            {
                slot = (slot + 1) & (PairSlots - 1);
            }

            if (_pairCount[slot] == 0)
            {
                return;
            }

            _pairs--;

            // Backward-shift deletion: every later entry of the run that could sit earlier moves up.
            int hole = slot;
            int next = (hole + 1) & (PairSlots - 1);
            while (_pairCount[next] != 0)
            {
                int home = PairSlot(_pairKey[next]);
                if (((next - home) & (PairSlots - 1)) >= ((next - hole) & (PairSlots - 1)))
                {
                    _pairKey[hole] = _pairKey[next];
                    _pairCount[hole] = _pairCount[next];
                    hole = next;
                }

                next = (next + 1) & (PairSlots - 1);
            }

            _pairCount[hole] = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int PairSlot(uint key)
        {
            ulong hash = key * 0x9E37_79B9_7F4A_7C15UL;
            return (int)((hash ^ (hash >> 32)) & (PairSlots - 1));
        }

        /// <summary>Orders token numbers by their bytes, a prefix before the tokens it begins.</summary>
        private readonly struct ByBytes(byte[] bytes, int[] offsets) : IComparer<int>
        {
            public int Compare(int x, int y) =>
                bytes.AsSpan(offsets[x], offsets[x + 1] - offsets[x]).SequenceCompareTo(
                    bytes.AsSpan(offsets[y], offsets[y + 1] - offsets[y]));
        }

        /// <summary>
        /// The reference's adaptive bar: raised when tokens come faster than the dictionary's room
        /// over the budget's bytes allows, lowered when they come slower, checked every so many
        /// tokens.
        /// </summary>
        private struct Threshold
        {
            private readonly int _capacity;
            private readonly long _budget;
            private readonly int _interval;
            private int _created;
            private long _scanned;
            private int _createdAtCheck;
            private long _scannedAtCheck;
            private int _checkpoint;

            internal Threshold(int capacity, long budget)
            {
                _capacity = capacity;
                _budget = budget;
                _interval = Math.Max(capacity / 128, 64);
                _checkpoint = _interval;
                Value = 2;
                _created = 0;
                _scanned = 0;
                _createdAtCheck = 0;
                _scannedAtCheck = 0;
            }

            internal int Value { get; private set; }

            internal readonly bool Exhausted => _scanned > _budget;

            internal void Scanned(int bytes) => _scanned += bytes;

            internal void Created()
            {
                _created++;
                if (_created >= _checkpoint)
                {
                    Rebalance();
                }
            }

            private void Rebalance()
            {
                long createdSince = _created - _createdAtCheck;
                long scannedSince = _scanned - _scannedAtCheck;
                double recent = scannedSince > 0 ? (double)createdSince / scannedSince : 1e9;
                long entriesLeft = _capacity > _created ? _capacity - _created : 1;
                long bytesLeft = _budget > _scanned ? _budget - _scanned : 1;
                double target = (double)entriesLeft / bytesLeft;
                double ratio = target > 0 ? recent / target : 1e9;
                if (ratio > 2.0 && Value < 255)
                {
                    Value++;
                }
                else if (ratio < 0.5 && Value > 2)
                {
                    Value--;
                }

                _createdAtCheck = _created;
                _scannedAtCheck = _scanned;
                _checkpoint = _created + _interval;
            }
        }
    }
}
