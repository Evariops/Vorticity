using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Paging;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The pairs of a group and a dictionary's code a slot's walks of one batch handed over, remembered in a table a slot
/// each by a hash of the pair, a later pair taking an earlier one's slot: a pair is passed over only where its slot holds
/// it, and a pair forgotten is handed over again, which a sink takes as once. The table is emptied at each batch, or
/// column: within a batch, every window of rows reads the same groups and the same dictionary.
/// </summary>
internal struct SeenPairs
{
    /// <summary>The bits of a pair's slot: 2,048 slots, 16 KiB, half of a first level of cache.</summary>
    internal const int Bits = 11;

    private ScratchBlock<ulong> _pairs;
    private long _batch;
    private int _node;

    /// <summary>The table for the batch and column of <paramref name="input"/>: as the walks before left it, or emptied for a new one.</summary>
    internal Span<ulong> Of(in BatchInput input)
    {
        if (_pairs.IsDefault || input.Batch == 0 || _batch != input.Batch || _node != input.Node)
        {
            Scratch.Grow(ref _pairs, 1 << Bits);

            // No pair is all ones: a group is never -1.
            _pairs.AsSpan(0, 1 << Bits).Fill(ulong.MaxValue);
            _batch = input.Batch;
            _node = input.Node;
        }

        return _pairs.AsSpan(0, 1 << Bits);
    }

    /// <summary>Gives the table back to the pool.</summary>
    internal void Release()
    {
        Scratch.Return(ref _pairs);
        this = default;
    }
}

/// <summary>What a text aggregate does with one value of one group; a struct, so the walk calls it without a virtual call.</summary>
internal interface IBytesSink
{
    void Take(int group, ReadOnlySpan<byte> value);
}

/// <summary>
/// A sink that takes a value of a group handed over again as once: an extreme, a cardinality. What a
/// walk of a dictionary's rows asks (<see cref="BytesWalk.Rows"/>), which forgets the pairs of a group and a code it handed
/// over and hands them over again (<see cref="SeenPairs"/>): a sink that counted each value it took would count wrong.
/// </summary>
internal interface IIdempotentBytesSink : IBytesSink
{
}

/// <summary>The values of a text or binary block handed to a sink in the form the block arrives in: once per constant, per run, per distinct code, or per row.</summary>
internal static class BytesWalk
{
    internal static void Range<TSink>(ref TSink sink, in BatchInput input, int start, int end, int group, ref MaskCache mask, ref CodeSet distinct)
        where TSink : struct, IBytesSink
    {
        CanonicalArena arena = input.Arena;
        int node = input.Node;
        switch (EncodedForms.EncodingOf(arena, node))
        {
            case ColumnEncoding.Constant:
                if (RowMasks.Count(mask.And(input, input.Selection, ArenaWords.Validity(arena, node)), start, end) > 0)
                {
                    sink.Take(group, BytesBlock.Constant(arena, node));
                }

                return;

            case ColumnEncoding.RunEnd:
            {
                int runs = EncodedForms.RunEnd(arena, node, out ReadOnlySpan<uint> ends);
                BytesBlock values = BytesBlock.Canonical(arena, runs, out ReadOnlySpan<ulong> valid);
                ReadOnlySpan<ulong> rows = mask.And(input, input.Selection, ArenaWords.Validity(arena, node));
                int r = Runs.FirstEndingAfter(ends, start);
                int runStart = r == 0 ? 0 : (int)ends[r - 1];
                for (; r < ends.Length && runStart < end; r++)
                {
                    int runEnd = Math.Min((int)ends[r], input.Rows);
                    if (StorageValues.IsValid(valid, r) && RowMasks.Count(rows, Math.Max(runStart, start), Math.Min(runEnd, end)) > 0)
                    {
                        sink.Take(group, values[r]);
                    }

                    runStart = runEnd;
                }

                return;
            }

            case ColumnEncoding.Dictionary:
            {
                int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
                BytesBlock dictionary = BytesBlock.Canonical(arena, entries, out ReadOnlySpan<ulong> valid);
                ReadOnlySpan<ulong> rows = mask.And(input, input.Selection, ArenaWords.Validity(arena, node));
                if (end - start < dictionary.Length)
                {
                    FewCodes(ref sink, ref distinct, codes, rows, start, end, group, dictionary, valid);
                }
                else
                {
                    ManyCodes(ref sink, ref distinct, codes, rows, start, end, group, dictionary, valid);
                }

                return;
            }

            default:
            {
                BytesBlock values = BytesBlock.Canonical(arena, node, out ReadOnlySpan<ulong> valid);
                RowCursor rows = new RowCursor(mask.And(input, input.Selection, valid), start, end);
                while (rows.Next(out int row))
                {
                    sink.Take(group, values[row]);
                }

                return;
            }
        }
    }

    /// <summary>The values of a range of fewer rows than its dictionary has codes, each once.</summary>
    /// <remarks>Each walk of a dictionary range is a method of its own, so that neither loop takes its shape from the other.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FewCodes<TSink>(
        ref TSink sink, ref CodeSet distinct, ReadOnlySpan<uint> codes, ReadOnlySpan<ulong> rows, int start, int end,
        int group, BytesBlock dictionary, ReadOnlySpan<ulong> valid)
        where TSink : struct, IBytesSink
    {
        foreach (int code in distinct.Few(codes, rows, start, end, dictionary.Length))
        {
            if (StorageValues.IsValid(valid, code))
            {
                sink.Take(group, dictionary[code]);
            }
        }
    }

    /// <summary>The values of a range as long as its dictionary or longer, each once, in code order.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ManyCodes<TSink>(
        ref TSink sink, ref CodeSet distinct, ReadOnlySpan<uint> codes, ReadOnlySpan<ulong> rows, int start, int end,
        int group, BytesBlock dictionary, ReadOnlySpan<ulong> valid)
        where TSink : struct, IBytesSink
    {
        Span<byte> seen = distinct.Table(dictionary.Length);
        RowCursor all = new RowCursor(rows, start, end);
        while (all.Next(out int row))
        {
            seen[(int)codes[row]] = 1;
        }

        for (int code = 0; code < seen.Length; code++)
        {
            if (seen[code] != 0 && StorageValues.IsValid(valid, code))
            {
                sink.Take(group, dictionary[code]);
            }
        }
    }

    /// <summary>
    /// The rows of a dictionary block, each its group's value through its code: a pair of a group and a code met again
    /// in the batch since it was last handed over is passed over, a sink taking a value of a group once as many times
    /// (<see cref="SeenPairs"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Coded<TSink>(ref TSink sink, in BatchInput input, ReadOnlySpan<int> groups, ref MaskCache mask, ref SeenPairs seen)
        where TSink : struct, IIdempotentBytesSink
    {
        CanonicalArena arena = input.Arena;
        int node = input.Node;
        int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
        BytesBlock dictionary = BytesBlock.Canonical(arena, entries, out ReadOnlySpan<ulong> valid);
        RowCursor rows = new RowCursor(mask.And(input, input.Selection, ArenaWords.Validity(arena, node)), input.Start, input.End);
        ref ulong first = ref MemoryMarshal.GetReference(seen.Of(input));
        while (rows.Next(out int row))
        {
            uint code = codes[row];
            if (!StorageValues.IsValid(valid, (int)code))
            {
                continue;
            }

            int group = groups[row];
            ulong pair = ((ulong)(uint)group << 32) | code;
            ref ulong slot = ref Unsafe.Add(ref first, (nint)((pair * 0x9E37_79B9_7F4A_7C15UL) >> (64 - SeenPairs.Bits)));
            if (slot == pair)
            {
                continue;
            }

            // Seen once it is taken: refused room, the batch comes again.
            sink.Take(group, dictionary[(int)code]);
            slot = pair;
        }
    }

    /// <summary>
    /// The rows of a block, each its group's value: once per row, but a dictionary's rows, whose pairs of a group and a
    /// code met again are passed over (<see cref="Coded"/>).
    /// </summary>
    internal static void Rows<TSink>(ref TSink sink, in BatchInput input, ReadOnlySpan<int> groups, ref MaskCache mask, ref SeenPairs seen)
        where TSink : struct, IIdempotentBytesSink
    {
        CanonicalArena arena = input.Arena;
        int node = input.Node;
        switch (EncodedForms.EncodingOf(arena, node))
        {
            case ColumnEncoding.Constant:
            {
                ReadOnlySpan<byte> value = BytesBlock.Constant(arena, node);
                RowCursor rows = new RowCursor(mask.And(input, input.Selection, ArenaWords.Validity(arena, node)), input.Start, input.End);
                while (rows.Next(out int row))
                {
                    sink.Take(groups[row], value);
                }

                return;
            }

            case ColumnEncoding.Dictionary:
                Coded(ref sink, input, groups, ref mask, ref seen);
                return;

            default:
            {
                BytesBlock values = BytesBlock.Canonical(arena, node, out ReadOnlySpan<ulong> valid);
                RowCursor rows = new RowCursor(mask.And(input, input.Selection, valid), input.Start, input.End);
                while (rows.Next(out int row))
                {
                    sink.Take(groups[row], values[row]);
                }

                return;
            }
        }
    }
}

/// <summary>
/// The ranks of a dictionary's values, the best the lowest, and for each group the best rank among the rows it was offered:
/// a row whose rank does not beat its group's is passed over without its text read.
/// </summary>
/// <remarks>
/// The ranks last as long as the dictionary, as a rule a chunk's, which every batch of its rows views. They are sorted once
/// the rows read under it have paid for them, so that a dictionary of many values over few rows is not ranked at all.
/// </remarks>
internal struct RankedCodes
{
    /// <summary>The rows a dictionary's value is read by, on average, before the ranks are worth their sort.</summary>
    private const int RowsForAValue = 4;

    /// <summary>The most groups whose best ranks are held, a mebibyte of them, which no budget counts.</summary>
    private const int MostGroups = 1 << 18;

    /// <summary>The rank of a null, which beats no group's.</summary>
    private const int Never = int.MaxValue;

    private ScratchBlock<int> _ranks;
    private ScratchBlock<int> _bests;
    private int _entries;
    private int _groups;

    // The dictionary the ranks are of, or the batch and the column when the arena does not name it, and the rows read under it.
    private CanonicalOrigin _origin;
    private long _batch;
    private int _node;
    private long _rows;

    /// <summary>
    /// Whether the rows of <paramref name="input"/>'s window are to be read by their ranks: those of <paramref name="dictionary"/>,
    /// sorted by the first window that finds them paid for, and room for the best of each of <paramref name="groups"/> groups.
    /// </summary>
    internal bool Ready(in BatchInput input, int values, BytesBlock dictionary, ReadOnlySpan<ulong> valid, int groups, bool max)
    {
        CanonicalOrigin origin = input.Arena.OriginOf(values);
        if (origin.IsKnown ? origin != _origin : _origin.IsKnown || input.Batch == 0 || _batch != input.Batch || _node != input.Node)
        {
            _origin = origin;
            _batch = input.Batch;
            _node = input.Node;
            _rows = 0;
            _entries = 0;
            _groups = 0;
        }

        _rows += input.End - input.Start;
        if (groups > MostGroups)
        {
            return false;
        }

        if (_entries == 0)
        {
            if (((long)RowsForAValue * dictionary.Length) + groups > _rows || !Rank(dictionary, valid, max))
            {
                return false;
            }

            _entries = dictionary.Length;
        }

        if (groups > _groups)
        {
            Scratch.GrowKeeping(ref _bests, groups);
            _bests.AsSpan(_groups, groups - _groups).Fill(Never);
            _groups = groups;
        }

        return true;
    }

    /// <summary>The rank of each code, and the best rank of each group, once the window is <see cref="Ready"/>.</summary>
    internal readonly ReadOnlySpan<int> Ranks => _ranks.AsSpan(0, _entries);

    internal readonly Span<int> Bests => _bests.AsSpan(0, _groups);

    /// <summary>Forgets which dictionary it was, once the groups are numbered again: the next window starts over.</summary>
    internal void Forget()
    {
        _origin = default;
        _batch = 0;
    }

    /// <summary>Gives the blocks back to the pool.</summary>
    internal void Release()
    {
        Scratch.Return(ref _ranks);
        Scratch.Return(ref _bests);
        this = default;
    }

    private bool Rank(BytesBlock dictionary, ReadOnlySpan<ulong> valid, bool max)
    {
        int count = dictionary.Length;
        ScratchBlock<ulong> sorted = default;
        try
        {
            Scratch.Grow(ref sorted, count);
            Span<ulong> ranks = sorted.AsSpan(0, count);
            if (count == 0 || !TextRanks.TryRank(new Values(dictionary, valid), ranks, descending: max, MemoryAccount.Kept, CancellationToken.None))
            {
                return false;
            }

            Scratch.Grow(ref _ranks, count);
            Span<int> into = _ranks.AsSpan(0, count);
            for (int code = 0; code < into.Length; code++)
            {
                into[code] = StorageValues.IsValid(valid, code) ? (int)ranks[code] : Never;
            }

            return true;
        }
        finally
        {
            Scratch.Return(ref sorted);
        }
    }

    /// <summary>The values of a dictionary, by code.</summary>
    private readonly ref struct Values(BytesBlock dictionary, ReadOnlySpan<ulong> valid) : ITexts
    {
        private readonly BytesBlock _dictionary = dictionary;
        private readonly ReadOnlySpan<ulong> _valid = valid;

        public bool Present(int position) => StorageValues.IsValid(_valid, position);

        public ReadOnlySpan<byte> Text(int position, Span<byte> buffer) => _dictionary[position];
    }
}

/// <summary>
/// A slot whose answers are bytes, a text's or a binary's: written into a result's column as they lie,
/// where a string a group decoded, then encoded again, made a million objects for the collector at a
/// million groups.
/// </summary>
internal interface IBytesResults
{
    /// <summary>Whether the slot's answers are bytes: a joined slot's are when its parts' are.</summary>
    bool HoldsBytes { get; }

    /// <summary>The bytes of <paramref name="groups"/>' answers appended to <paramref name="store"/>, a null where a group has none.</summary>
    void AppendBytes(VarBinStore store, ReadOnlySpan<int> groups);
}

/// <summary>
/// The smallest or largest text or binary value of each group, in byte order: the values' bytes in
/// pages the slot shares among its groups, no object per group nor an allocation per value as values
/// come and go. A value longer than the room of the one it
/// replaces moves to the end of the last page and leaves that room behind; the pages are compacted
/// when what they leave behind outgrows what they hold.
/// </summary>
internal sealed class BytesExtremeSlot<TResult> : AggregateSlot<TResult>, IBytesResults
{
    /// <summary>
    /// The bytes of a page; a value longer than a quarter of one takes a page of its own. Past the large
    /// objects' threshold: a page lives as long as its groups, which no collection should copy. At 64 KiB,
    /// a million groups' pages on fourteen lanes were copied by every compacting collection, a fifth of
    /// the query's cycles.
    /// </summary>
    internal const int PageBytes = 1 << 17;

    private readonly bool _max;
    private readonly ColumnShape _shape;

    // Each group's value: the page and the offset its bytes start at, and its length, -1 for none.
    private Block<long> _at;
    private Block<int> _lengths;
    private int _groups;

    // The pages, each the bytes of a block rented its whole class long; the list of them, which holds references, the
    // slot's own.
    private byte[][] _pages = [];
    private int _pageCount;
    private int _fill = -1;
    private int _used;

    // The bytes of the page the values fill: 4 KiB at first, then twice the one before, up to a page. A
    // lane's table that goes to the scratch, or a part of one read back, holds a few groups.
    private int _fillBytes;

    /// <summary>The bytes of the first page the values fill.</summary>
    private const int FirstPageBytes = 4096;

    // The bytes of the pages, and the rooms of the values they hold.
    private long _paged;
    private long _held;

    private MaskCache _rows;
    private SeenPairs _seen;
    private RankedCodes _ranked;
    private CodeSet _distinct;

    // The account the slot's blocks and pages are rented under, the query's memory's.
    private TableArrays _account = TableArrays.Uncounted;

    internal override void Govern(TableArrays account) => _account = account;

    /// <summary>The pages, the array listing them, and where each group's value lies, back to the account.</summary>
    internal override void Release()
    {
        for (int p = 0; p < _pageCount; p++)
        {
            GivePage(_pages[p]);
        }

        _account.Disown(_pages);
        _account.Return(_at);
        _account.Return(_lengths);
        _pages = [];
        _pageCount = 0;
        _fill = -1;
        _used = 0;
        _fillBytes = 0;
        _paged = 0;
        _held = 0;
        _at = default;
        _lengths = default;
        _groups = 0;
        _rows.Release();
        _seen.Release();
        _ranked.Release();
        _distinct.Release();
    }

    internal BytesExtremeSlot(ColumnShape shape, bool max)
    {
        _shape = shape;
        _max = max;
    }

    /// <summary>The arrays of bytes the slot holds its values in: its pages, whatever its groups.</summary>
    internal int Pages => _pageCount;

    /// <summary>The most pages it held at once, which its release leaves: what a test reads once the query is done.</summary>
    internal int MostPages { get; private set; }

    /// <summary>The bytes of its pages, counted as it takes them.</summary>
    internal long PagedBytes => _paged;

    /// <summary>The values of the dictionary last read that are ranked, none when it is not: what a test reads.</summary>
    internal int RankedValues => _ranked.Ranks.Length;

    /// <summary>Its pages, counted as it takes them, and where each group's value lies.</summary>
    internal override long Footprint =>
        _paged + ((long)_at.Length * sizeof(long)) + ((long)_lengths.Length * sizeof(int)) + ((long)_pages.Length * IntPtr.Size);

    internal override void EnsureGroups(int groups)
    {
        // Each against its own length: refused between the two, the second is still to grow.
        if (groups > _at.Length)
        {
            TableArrays.Resize(_account, ref _at, Scratch.Capacity(groups, _at.Length));
        }

        if (groups > _lengths.Length)
        {
            TableArrays.Resize(_account, ref _lengths, Scratch.Capacity(groups, _lengths.Length));
        }

        _lengths.AsSpan(_groups, Math.Max(0, groups - _groups)).Fill(-1);
        _groups = Math.Max(_groups, groups);
    }

    internal override void StepRange(in BatchInput input, int start, int end, int group)
    {
        Sink sink = new Sink(this);
        BytesWalk.Range(ref sink, input, start, end, group, ref _rows, ref _distinct);
    }

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups)
    {
        CanonicalArena arena = input.Arena;
        int node = input.Node;
        ColumnEncoding encoding = EncodedForms.EncodingOf(arena, node);
        if (encoding == ColumnEncoding.Dictionary)
        {
            int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
            BytesBlock dictionary = BytesBlock.Canonical(arena, entries, out ReadOnlySpan<ulong> valid);
            if (_ranked.Ready(input, entries, dictionary, valid, _groups, _max))
            {
                Ranked(dictionary, codes, _rows.And(input, input.Selection, ArenaWords.Validity(arena, node)), groups, input.Start, input.End);
                return;
            }
        }
        else if (encoding != ColumnEncoding.Constant)
        {
            BytesBlock values = BytesBlock.Canonical(arena, node, out ReadOnlySpan<ulong> valid);
            if (_rows.And(input, input.Selection, valid).IsEmpty)
            {
                Chunked(values, groups, input.Start, input.End);
                return;
            }
        }

        Sink sink = new Sink(this);
        BytesWalk.Rows(ref sink, input, groups, ref _rows, ref _seen);
    }

    /// <summary>The rows of a dictionary block whose values are ranked: a row whose rank beats its group's best is offered.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Ranked(BytesBlock dictionary, ReadOnlySpan<uint> codes, ReadOnlySpan<ulong> rows, ReadOnlySpan<int> groups, int start, int end)
    {
        ReadOnlySpan<int> ranks = _ranked.Ranks;
        Span<int> bests = _ranked.Bests;
        if (rows.IsEmpty)
        {
            codes = codes[start..end];
            groups = groups.Slice(start, codes.Length);
            for (int i = 0; i < codes.Length; i++)
            {
                int rank = ranks[(int)codes[i]];
                ref int best = ref bests[groups[i]];
                if (rank < best)
                {
                    Offer(groups[i], dictionary[(int)codes[i]]);
                    best = rank;
                }
            }

            return;
        }

        RowCursor picked = new RowCursor(rows, start, end);
        while (picked.Next(out int row))
        {
            int rank = ranks[(int)codes[row]];
            ref int best = ref bests[groups[row]];
            if (rank < best)
            {
                Offer(groups[row], dictionary[(int)codes[row]]);
                best = rank;
            }
        }
    }

    /// <summary>The rows <see cref="Chunked"/> takes at a time: where their groups' values lie, on the stack.</summary>
    private const int Chunk = 256;

    /// <summary>
    /// Every row of the window offered, <see cref="Chunk"/> rows at a time:
    /// where each row's group holds its value, then each compared with its row's, no row waiting on
    /// another; then the rows that beat it offered in their order, a group two rows beat taking the
    /// better. At a million groups a row's offer read three lines, one after the other: the group's
    /// length, where its value lies, then its bytes, each a miss.
    /// </summary>
    [SkipLocalsInit]
    private void Chunked(BytesBlock values, ReadOnlySpan<int> groups, int start, int end)
    {
        Span<long> at = stackalloc long[Chunk];
        Span<int> lengths = stackalloc int[Chunk];
        for (int first = start; first < end; first += Chunk)
        {
            int count = Math.Min(Chunk, end - first);
            for (int i = 0; i < count; i++)
            {
                int group = groups[first + i];
                lengths[i] = _lengths[group];
                at[i] = _at[group];
            }

            // A row its group's value beats, or ties, is left out: the value only gets better.
            for (int i = 0; i < count; i++)
            {
                int length = lengths[i];
                if (length >= 0)
                {
                    long place = at[i];
                    int order = values[first + i].SequenceCompareTo(_pages[(int)(place >> 32)].AsSpan((int)place, length));
                    lengths[i] = (_max ? order <= 0 : order >= 0) ? int.MinValue : length;
                }
            }

            for (int i = 0; i < count; i++)
            {
                if (lengths[i] != int.MinValue)
                {
                    Offer(groups[first + i], values[first + i]);
                }
            }
        }
    }

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        BytesExtremeSlot<TResult> source = (BytesExtremeSlot<TResult>)other;
        for (int i = 0; i < from.Length; i++)
        {
            int g = from[i];
            if (source._lengths[g] >= 0)
            {
                Offer(into[i], source.ValueOf(g));
            }
        }
    }

    internal override void Keep(ReadOnlySpan<int> groups)
    {
        // The values of the groups left out stay in the pages until the next compaction.
        _ranked.Forget();
        long held = 0;
        for (int i = 0; i < groups.Length; i++)
        {
            _at[i] = _at[groups[i]];
            int length = _lengths[i] = _lengths[groups[i]];
            held += length < 0 ? 0 : RoomOf(length);
        }

        // The groups past them are emptied again when they are made.
        _groups = groups.Length;
        _held = held;
        if (held == 0)
        {
            KeepOnePage();
        }
    }

    /// <summary>No value is held any more: the page being filled serves again from its start, and the others go back.</summary>
    private void KeepOnePage()
    {
        byte[]? kept = _fill < 0 ? null : _pages[_fill];
        for (int p = 0; p < _pageCount; p++)
        {
            if (p != _fill)
            {
                GivePage(_pages[p]);
            }

            _pages[p] = null!;
        }

        _pageCount = 0;
        _fill = -1;
        _used = 0;
        _paged = 0;
        if (kept is not null)
        {
            _pages[_pageCount++] = kept;
            _fill = 0;
            _paged = kept.Length;
        }
    }

    internal override TResult Result(int group) =>
        _lengths[group] < 0 ? default! : StorageValues.BytesToClr<TResult>(ValueOf(group), _shape);

    internal override bool SpillsStates => true;

    /// <summary>A value offered again changes nothing.</summary>
    internal override bool Grows => true;

    /// <summary>Each group's value after its length, -1 for a group with none.</summary>
    internal override void WriteStates(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        foreach (int group in groups)
        {
            if (_lengths[group] < 0)
            {
                buffer.Write(-1);
            }
            else
            {
                buffer.WriteBytes(ValueOf(group));
            }
        }
    }

    internal override void ReadStates(ref SpillReader reader, int count)
    {
        EnsureGroups(count);
        for (int group = 0; group < count; group++)
        {
            int length = reader.Read<int>();
            if (length >= 0)
            {
                Offer(group, reader.Bytes(length));
            }
        }
    }

    public bool HoldsBytes => true;

    /// <summary>The bytes of <paramref name="groups"/>' values written as they lie, a null for a group with none.</summary>
    public void AppendBytes(VarBinStore store, ReadOnlySpan<int> groups)
    {
        for (int i = 0; i < groups.Length; i++)
        {
            int group = groups[i];
            if (_lengths[group] < 0)
            {
                store.AppendNulls(1);
            }
            else
            {
                // A value of the column the reader checked as it decoded it.
                store.AppendValidated(ValueOf(group));
            }
        }
    }

    private ReadOnlySpan<byte> ValueOf(int group)
    {
        long at = _at[group];
        return _pages[(int)(at >> 32)].AsSpan((int)at, _lengths[group]);
    }

    /// <summary>Keeps <paramref name="value"/> for <paramref name="group"/> when it beats the value the group holds.</summary>
    internal void Offer(int group, ReadOnlySpan<byte> value)
    {
        int length = _lengths[group];
        if (length >= 0)
        {
            int order = value.SequenceCompareTo(ValueOf(group));
            if (_max ? order <= 0 : order >= 0)
            {
                return;
            }

            // In the room of the value it replaces when it fits; that room left behind otherwise.
            if (value.Length <= RoomOf(length))
            {
                long at = _at[group];
                value.CopyTo(_pages[(int)(at >> 32)].AsSpan((int)at));
                _held += RoomOf(value.Length) - RoomOf(length);
                _lengths[group] = value.Length;
                return;
            }

        }

        // Its place first: refused room, the group keeps the value it had.
        _at[group] = Place(value);
        _lengths[group] = value.Length;
        _held += RoomOf(value.Length) - (length < 0 ? 0 : RoomOf(length));
    }

    /// <summary>Copies <paramref name="value"/> to the end of the last page, or to a page of its own when it is long.</summary>
    private long Place(ReadOnlySpan<byte> value)
    {
        int room = RoomOf(value.Length);
        if (room > PageBytes / 4)
        {
            int own = AddPage(room);
            value.CopyTo(_pages[own]);
            return (long)own << 32;
        }

        if (_fill < 0 || _used + room > _fillBytes)
        {
            // A page more, unless the pages leave behind more than they hold: they are compacted first.
            if (_paged - _held > _held + PageBytes)
            {
                Compact();
            }

            if (_fill < 0 || _used + room > _fillBytes)
            {
                int bytes = Math.Min(PageBytes, Math.Max(FirstPageBytes, Math.Max(room, 2 * _fillBytes)));
                _fill = AddPage(bytes);
                _fillBytes = bytes;
                _used = 0;
            }
        }

        long at = ((long)_fill << 32) | (uint)_used;
        value.CopyTo(_pages[_fill].AsSpan(_used));
        _used += room;
        return at;
    }

    /// <summary>Copies every value held into new pages, in the order of the groups, and drops the old ones.</summary>
    private void Compact()
    {
        // All it may take at once, twice the values at most by the pages they are cut in: it is not to stop halfway.
        if (!_account.TryAhead((2 * _held) + (2L * PageBytes) + ((long)_pages.Length * IntPtr.Size)))
        {
            return;
        }

        byte[][] pages = _pages;
        int held = _pageCount;
        _pages = [];
        _pageCount = 0;
        _fill = -1;
        _used = 0;
        _paged = 0;
        for (int g = 0; g < _groups; g++)
        {
            int length = _lengths[g];
            if (length >= 0)
            {
                long at = _at[g];
                _at[g] = Place(pages[(int)(at >> 32)].AsSpan((int)at, length));
            }
        }

        // The old pages go back to the account, and the array that listed them to the collector.
        for (int p = 0; p < held; p++)
        {
            GivePage(pages[p]);
        }

        _account.Disown(pages);
    }

    private int AddPage(int bytes)
    {
        if (_pageCount == _pages.Length)
        {
            TableArrays.ResizeOwned(_account, ref _pages, Math.Max(4, _pageCount * 2));
        }

        // Its whole class, so that the page's length is all its bytes and what the account counts of it.
        byte[] page = _account.Rent<byte>((int)Blocks.BytesFor<byte>(bytes), zeroed: false).Bytes!;
        _pages[_pageCount] = page;
        _paged += page.Length;
        MostPages = Math.Max(MostPages, _pageCount + 1);
        return _pageCount++;
    }

    /// <summary>A page of the slot's given back to its account.</summary>
    private void GivePage(byte[] page) => _account.Return(Block<byte>.Over(page, page.Length));

    /// <summary>The bytes a value of <paramref name="length"/> takes in a page: whole words, so that a value a little longer still fits.</summary>
    private static int RoomOf(int length) => (length + 7) & ~7;

    private readonly struct Sink : IIdempotentBytesSink
    {
        private readonly BytesExtremeSlot<TResult> _slot;

        internal Sink(BytesExtremeSlot<TResult> slot) => _slot = slot;

        public void Take(int group, ReadOnlySpan<byte> value) => _slot.Offer(group, value);
    }
}
