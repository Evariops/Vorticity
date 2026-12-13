using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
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
/// A sink that takes a value of a group handed over again as once: an extreme, a distinct count, a cardinality. What a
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

            slot = pair;
            sink.Take(group, dictionary[(int)code]);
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

    /// <summary>Its pages, counted as it takes them, and where each group's value lies.</summary>
    internal override long Footprint =>
        _paged + ((long)_at.Length * sizeof(long)) + ((long)_lengths.Length * sizeof(int)) + ((long)_pages.Length * IntPtr.Size);

    internal override void EnsureGroups(int groups)
    {
        if (groups > _at.Length)
        {
            int grown = Scratch.Capacity(groups, _at.Length);
            TableArrays.Resize(_account, ref _at, grown);
            TableArrays.Resize(_account, ref _lengths, grown);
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
        if (EncodedForms.EncodingOf(arena, node) is not (ColumnEncoding.Constant or ColumnEncoding.Dictionary))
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
    }

    internal override TResult Result(int group) =>
        _lengths[group] < 0 ? default! : StorageValues.BytesToClr<TResult>(ValueOf(group), _shape);

    internal override bool SpillsStates => true;

    /// <summary>Where each group's value lies, and the pages new values take at the mean of those held, past the last page's room.</summary>
    internal override long GrowthFor(int more)
    {
        long bytes = TableGrowth.Of(_groups, more, _at.Length, _at.Length, sizeof(long) + sizeof(int));
        long mean = _groups > 0 ? (_held / _groups) + 8 : 16;
        long past = (more * mean) - (_fill < 0 ? 0 : _fillBytes - _used);
        return past <= 0 ? bytes : bytes + (((past + PageBytes - 1) / PageBytes) * PageBytes);
    }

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

            _held -= RoomOf(length);
            _lengths[group] = -1;
        }

        _at[group] = Place(value);
        _lengths[group] = value.Length;
        _held += RoomOf(value.Length);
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
                _fillBytes = Math.Min(PageBytes, Math.Max(FirstPageBytes, Math.Max(room, 2 * _fillBytes)));
                _fill = AddPage(_fillBytes);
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

/// <summary>The distinct non-null text or binary values of each group, keyed by group and value in one table.</summary>
internal sealed class BytesDistinctSlot : AggregateSlot<long>, IPairedSlot
{
    private ByteKeyTable _seen = new ByteKeyTable();
    private Block<long> _counts;
    private int _groups;
    private ScratchBlock<byte> _key;
    private MaskCache _rows;
    private SeenPairs _met;
    private CodeSet _distinct;

    // Each pair chained to the pair its group met before, by their numbers in the table plus one, and
    // each group's last pair: a group's pairs read without another's.
    private Block<int> _next;
    private Block<int> _first;

    // The account the table, the counts and the chains grow under, the query's memory's.
    private TableArrays _account = TableArrays.Uncounted;

    /// <summary>The account the slot grows from, set as it is made, before any pair: its table made again on it.</summary>
    internal override void Govern(TableArrays account)
    {
        _account = account;
        _seen = new ByteKeyTable(account);
    }

    /// <summary>The table of pairs, the counts and the chains, back to the account.</summary>
    internal override void Release()
    {
        _seen.Release();
        Scratch.Return(ref _key);
        _account.Return(_counts);
        _account.Return(_next);
        _account.Return(_first);
        _counts = default;
        _next = default;
        _first = default;
        _groups = 0;
        _rows.Release();
        _met.Release();
        _distinct.Release();
    }

    internal override void EnsureGroups(int groups)
    {
        if (groups > _counts.Length)
        {
            TableArrays.Resize(_account, ref _counts, Scratch.Capacity(groups, _counts.Length));
        }

        if (groups > _first.Length)
        {
            TableArrays.Resize(_account, ref _first, Scratch.Capacity(groups, _first.Length));
        }

        _groups = Math.Max(_groups, groups);
    }

    internal override void StepRange(in BatchInput input, int start, int end, int group)
    {
        Sink sink = new Sink(this);
        BytesWalk.Range(ref sink, input, start, end, group, ref _rows, ref _distinct);
    }

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups)
    {
        Sink sink = new Sink(this);
        BytesWalk.Rows(ref sink, input, groups, ref _rows, ref _met);
    }

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        // Every group of the other: its pairs in the order they lie, each to its group's target. Some
        // of them, a part of a parallel merge: their chains alone.
        BytesDistinctSlot source = (BytesDistinctSlot)other;
        ByteKeyTable seen = source._seen;
        if (from.Length == source._groups && Numbers.AreUpto(from))
        {
            for (int i = 0; i < seen.Count; i++)
            {
                ReadOnlySpan<byte> key = seen.KeyOf(i);
                Add(into[BinaryPrimitives.ReadInt32LittleEndian(key)], key[4..]);
            }

            return;
        }

        Block<int> next = source._next;
        for (int i = 0; i < from.Length; i++)
        {
            int group = from[i];
            for (int number = group < source._first.Length ? source._first[group] : 0; number != 0; number = next[number - 1])
            {
                Add(into[i], seen.KeyOf(number - 1)[4..]);
            }
        }
    }

    internal override long Result(int group) => _counts[group];

    internal override bool SpillsStates => true;

    /// <summary>The counts and chains of the groups, and the table of pairs and their chains, a new pair a row at most.</summary>
    internal override long GrowthFor(int more) => GrowthFor(more, more);

    /// <summary>The counts and chains of the new groups, and every pair of the other's, which may all be new where their groups are not.</summary>
    internal override long GrowthFor(AggregateSlot from, int groups) => GrowthFor(groups, (int)((BytesDistinctSlot)from).Pairs);

    private long GrowthFor(int groups, int pairs) =>
        TableGrowth.Of(_groups, groups, Math.Min(_counts.Length, _first.Length), Math.Min(_counts.Length, _first.Length), sizeof(long) + sizeof(int))
        + _seen.GrowthFor(pairs)
        + TableGrowth.Of(_seen.Count, pairs, _next.Length, _next.Length, sizeof(int));

    /// <summary>Each group's values, their number first, each after its length.</summary>
    internal override void WriteStates(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        foreach (int group in groups)
        {
            int at = buffer.Length;
            buffer.Write(0);
            int values = 0;
            for (int number = group < _first.Length ? _first[group] : 0; number != 0; number = _next[number - 1])
            {
                buffer.WriteBytes(_seen.KeyOf(number - 1)[4..]);
                values++;
            }

            buffer.Patch(at, values);
        }
    }

    internal override void ReadStates(ref SpillReader reader, int count)
    {
        EnsureGroups(count);
        for (int group = 0; group < count; group++)
        {
            int values = reader.Read<int>();
            for (int v = 0; v < values; v++)
            {
                Add(group, reader.Bytes());
            }
        }
    }

    internal override bool CountsPairs => true;

    internal override void ReadStates(ref SpillReader reader, int count, PairPass pass)
    {
        if (pass.Whole)
        {
            ReadStates(ref reader, count);
            return;
        }

        EnsureGroups(count);
        for (int group = 0; group < count; group++)
        {
            int values = reader.Read<int>();
            for (int v = 0; v < values; v++)
            {
                ReadOnlySpan<byte> value = reader.Bytes();
                if (pass.Keeps(PairPass.Of(value)))
                {
                    Add(group, value);
                }
            }
        }
    }

    internal override void PassDone(bool last)
    {
        _first.Clear();
        if (!last)
        {
            _seen.Clear();
            return;
        }

        _seen.Release();
        _seen = new ByteKeyTable(_account);
        _account.Return(_next);
        _next = default;
    }

    public long Pairs => _seen.Count;

    public async Task MergeInPartsAsync(AggregateSlot[] slots, int[][] maps, int groups, int parts, Execution.Spread degree, QueryMemory? memory, CancellationToken cancellationToken)
    {
        BytesDistinctSlot[] all = new BytesDistinctSlot[slots.Length];
        for (int p = 0; p < slots.Length; p++)
        {
            all[p] = (BytesDistinctSlot)slots[p];
        }

        // Each lane's pairs placed by part, the hash of the value under its group's target, then each
        // part's pairs from every lane made distinct. With many more groups than parts, a part owns its
        // groups whole and counts them where the slot keeps them: no count of every group a part; unless
        // a group's pairs outweigh the other parts (PairedParts.Lopsided), cut by the pairs' hash then.
        int shift = 64 - BitOperations.Log2((uint)parts);
        ((int[] Placed, int[] Starts)[] cuts, bool byGroup, long cut) = await PairedParts.CutAsync(
            Array.ConvertAll(all, static lane => lane._seen.Count),
            (p, group, partOf) => all[p].PartsOf(maps[p], shift, parts, group, partOf),
            groups,
            parts,
            degree,
            memory,
            cancellationToken).ConfigureAwait(false);

        // The parts' tables, and their counts by group when cut by hash, grow under one account of the query's memory, each
        // block reserved as it is taken: they were built uncounted and asked of the budget once released, after their peak.
        TableArrays tables = TableArrays.OfParts(memory);
        Block<long>[] counts = new Block<long>[parts];
        try
        {
            if (byGroup)
            {
                EnsureGroups(groups);
                _counts.AsSpan(0, groups).Clear();
            }

            Block<long> owned = _counts;
            await SideBySide.RunAsync(
                parts,
                part =>
                {
                    ByteKeyTable distinct = new ByteKeyTable(tables);
                    ScratchBlock<byte> key = default;
                    try
                    {
                        Span<long> count = byGroup ? owned.AsSpan() : (counts[part] = tables.Rent<long>(groups, zeroed: true)).AsSpan();
                        for (int p = 0; p < all.Length; p++)
                        {
                            (int[] placed, int[] starts) = cuts[p];
                            int[] map = maps[p];
                            ByteKeyTable lane = all[p]._seen;
                            for (int i = starts[part]; i < starts[part + 1]; i++)
                            {
                                ReadOnlySpan<byte> pair = lane.KeyOf(placed[i]);
                                int group = map[BinaryPrimitives.ReadInt32LittleEndian(pair)];
                                Scratch.Grow(ref key, pair.Length);
                                BinaryPrimitives.WriteInt32LittleEndian(key, group);
                                pair[4..].CopyTo(key.AsSpan(4));
                                distinct.GetOrAdd(key.AsSpan(0, pair.Length), out bool added);
                                if (added)
                                {
                                    count[group]++;
                                }
                            }
                        }
                    }
                    finally
                    {
                        Scratch.Return(ref key);
                        distinct.Release();
                    }
                },
                degree,
                cancellationToken).ConfigureAwait(false);

            if (!byGroup)
            {
                EnsureGroups(groups);
                _counts.Clear();
                foreach (Block<long> count in counts)
                {
                    for (int group = 0; group < groups; group++)
                    {
                        _counts[group] += count[group];
                    }
                }
            }
        }
        finally
        {
            foreach (Block<long> count in counts)
            {
                tables.Return(count);
            }

            memory?.LetGo(cut);
        }

        _seen.Clear();
        _first.Clear();
    }

    /// <summary>
    /// Each of the table's pairs' part, into <paramref name="partOf"/>: the top bits past <paramref name="shift"/> of its
    /// value's hash under its group's target, or with <paramref name="byGroup"/> of its group's target alone; where each
    /// part starts once placed (<see cref="PairedParts.CutAsync"/>).
    /// </summary>
    private int[] PartsOf(int[] map, int shift, int parts, bool byGroup, int[] partOf)
    {
        int count = _seen.Count;
        int[] starts = new int[parts + 1];
        for (int number = 0; number < count; number++)
        {
            ReadOnlySpan<byte> pair = _seen.KeyOf(number);
            int target = map[BinaryPrimitives.ReadInt32LittleEndian(pair)];
            int part = byGroup
                ? (int)(((ulong)(uint)target * 0x9E37_79B9_7F4A_7C15UL) >> shift)
                : (int)(KeyHash.Pair(KeyHash.Bytes(pair[4..]), 0, target) >> shift);
            partOf[number] = part;
            starts[part + 1]++;
        }

        for (int part = 0; part < parts; part++)
        {
            starts[part + 1] += starts[part];
        }

        return starts;
    }

    /// <summary>The table of its (group, value) pairs, their chains, and the counts.</summary>
    internal override long Footprint =>
        _seen.Footprint + ((long)_counts.Length * sizeof(long)) + ((long)(_next.Length + _first.Length) * sizeof(int)) + _key.Length;

    internal override void Keep(ReadOnlySpan<int> groups)
    {
        // The pairs of the groups kept, their chains alone read: the values, each after its length, in
        // one buffer, then a table emptied of every pair, which takes them back under their new groups. The buffer grows
        // under the slot's account and goes back once read: an array grown at every batch a stream closed was the heap's.
        Block<byte> values = default;
        try
        {
            int used = 0;
            for (int i = 0; i < groups.Length; i++)
            {
                for (int number = _first[groups[i]]; number != 0; number = _next[number - 1])
                {
                    ReadOnlySpan<byte> value = _seen.KeyOf(number - 1)[4..];
                    if (values.Length < used + 8 + value.Length)
                    {
                        TableArrays.Resize(_account, ref values, Scratch.Capacity(used + 8 + value.Length, values.Length));
                    }

                    BinaryPrimitives.WriteInt32LittleEndian(values.AsSpan(used), i);
                    BinaryPrimitives.WriteInt32LittleEndian(values.AsSpan(used + 4), value.Length);
                    value.CopyTo(values.AsSpan(used + 8));
                    used += 8 + value.Length;
                }
            }

            _seen.Clear();
            _first.Clear();
            for (int i = 0; i < groups.Length; i++)
            {
                _counts[i] = _counts[groups[i]];
            }

            _counts.AsSpan(groups.Length, _groups - groups.Length).Clear();
            _groups = groups.Length;
            for (int at = 0; at < used;)
            {
                int group = BinaryPrimitives.ReadInt32LittleEndian(values.AsSpan(at));
                int length = BinaryPrimitives.ReadInt32LittleEndian(values.AsSpan(at + 4));
                Chain(group, values.AsSpan(at + 8, length));
                at += 8 + length;
            }
        }
        finally
        {
            _account.Return(values);
        }
    }

    private void Add(int group, ReadOnlySpan<byte> value)
    {
        if (Chain(group, value))
        {
            _counts[group]++;
        }
    }

    /// <summary>Adds the pair to the table, chained to its group's pair before it; whether it was new.</summary>
    private bool Chain(int group, ReadOnlySpan<byte> value)
    {
        int length = 4 + value.Length;
        Scratch.Grow(ref _key, length);
        BinaryPrimitives.WriteInt32LittleEndian(_key, group);
        value.CopyTo(_key.AsSpan(4));
        int number = _seen.GetOrAdd(_key.AsSpan(0, length), out bool added);
        if (added)
        {
            if (number >= _next.Length)
            {
                TableArrays.Resize(_account, ref _next, Scratch.Capacity(number + 1, _next.Length));
            }

            _next[number] = _first[group];
            _first[group] = number + 1;
        }

        return added;
    }

    private readonly struct Sink : IIdempotentBytesSink
    {
        private readonly BytesDistinctSlot _slot;

        internal Sink(BytesDistinctSlot slot) => _slot = slot;

        public void Take(int group, ReadOnlySpan<byte> value) => _slot.Add(group, value);
    }
}
