using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Indexes;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>
/// The groups that lanes laid out in pages, cut in packets that each merge apart: by the bits of their keys' hash, so that a
/// key is in one packet whichever lane met it; or, for the distinct values of a few groups too large to be held whole, by
/// the bits of the values' hash, one share of every group in each.
/// </summary>
/// <remarks>
/// A page holds whole chunks (<see cref="ChunkPager"/>), each the keys then the states of a few groups
/// (<see cref="AggregationPartition.WriteChunk"/>). A chunk no page holds has a queue of its own.
/// </remarks>
internal sealed class Packets
{
    /// <summary>The bits a packet that outgrows the memory is cut by again: 16 packets of it.</summary>
    internal const int DeeperBits = 4;

    private readonly Work _work;
    private readonly Lock _gate = new Lock();
    private readonly Spool?[] _pages;
    private readonly List<Spool>?[] _large;
    private long _groups;
    private long _bytes;

    /// <summary>
    /// Packets by <paramref name="bits"/> bits of a hash, past the first <paramref name="depth"/>, which every group or value
    /// in them shares: those of <paramref name="prefix"/>.
    /// </summary>
    /// <param name="work">The work they are of.</param>
    /// <param name="bits">The bits that tell them apart.</param>
    /// <param name="depth">Those before, the same in all of them.</param>
    /// <param name="prefix">What those are.</param>
    /// <param name="byValue">Whether the hash is that of the groups' distinct values.</param>
    /// <param name="isInOrder">Whether one table lays its groups out in their order.</param>
    /// <param name="part">The column of a composite key whose value alone is hashed (<see cref="Part"/>); -1 for the whole key.</param>
    internal Packets(Work work, int bits, int depth = 0, long prefix = 0, bool byValue = false, bool isInOrder = false, int part = -1)
    {
        Part = part;
        _work = work;
        Bits = bits;
        Depth = depth;
        Prefix = prefix;
        ByValue = byValue;
        IsInOrder = isInOrder;
        _pages = new Spool?[1 << bits];
        _large = new List<Spool>?[1 << bits];
        _met = byValue ? new byte[1 << MetPrecision] : [];
    }

    /// <summary>Packets of the groups of an integer key whose values lie side by side, each a run of <paramref name="runs"/>.</summary>
    internal Packets(Work work, ValueRuns runs)
    {
        _work = work;
        Runs = runs;
        _pages = new Spool?[runs.Count];
        _large = new List<Spool>?[runs.Count];
    }

    /// <summary>
    /// The column of a composite key the packets are cut by, the one of the most values: each is then in one packet, and looked
    /// up in one table, rather than in as many as it has groups. -1 for the whole key's hash.
    /// </summary>
    internal int Part { get; } = -1;

    /// <summary>The runs of values the packets are; null for packets by hash.</summary>
    internal ValueRuns? Runs { get; }

    /// <summary>How many there are.</summary>
    internal int Count => _pages.Length;

    /// <summary>The bits of the hash that tell them apart.</summary>
    internal int Bits { get; }

    /// <summary>The bits of the hash before those, the same in all of them.</summary>
    internal int Depth { get; }

    /// <summary>What those bits are.</summary>
    internal long Prefix { get; }

    /// <summary>Whether they cut the distinct values of the groups, and not the groups.</summary>
    internal bool ByValue { get; }

    /// <summary>Of packets by value, the bits of the keys' hash that all their groups share: a table that merged a packet by key cut them.</summary>
    internal int KeyDepth { get; init; }

    // Of packets by value, a sketch of their groups: each packet has them all, whichever table laid them out.
    private readonly byte[] _met = [];

    private const int MetPrecision = 8;

    /// <summary>
    /// Whether they cut the values of more groups than one table counts under <paramref name="limit"/> bytes: each packet has the
    /// keys of all of them, however few of their values, and cut again it would weigh as much.
    /// </summary>
    internal bool HasManyGroups(long limit)
    {
        if (!ByValue)
        {
            return false;
        }

        lock (_gate)
        {
            return HyperLogLog.Estimate(_met, MetPrecision) > Math.Max(LeastGroups, limit / BytesOfAGroup);
        }
    }

    /// <summary>The bytes of the memory a group whose values are counted a share at a time is worth: its states, and its part of a share.</summary>
    private const int BytesOfAGroup = 16 << 10;

    private const int LeastGroups = 64;

    /// <summary>Notes the groups of <paramref name="hashes"/>, about to be laid out by value.</summary>
    internal void Meets(ReadOnlySpan<ulong> hashes)
    {
        lock (_gate)
        {
            foreach (ulong hash in hashes)
            {
                ref byte held = ref _met[HyperLogLog.Register(hash, MetPrecision)];
                held = Math.Max(held, HyperLogLog.Rank(hash, MetPrecision));
            }
        }
    }

    /// <summary>
    /// Whether one table alone lays its groups out here, whole and in the order they are to be read: a chunk no page holds
    /// then stays among the others.
    /// </summary>
    internal bool IsInOrder { get; }

    /// <summary>The groups laid out so far, one as many times as a lane laid it out.</summary>
    internal long Groups => Atomic.Read(in _groups);

    /// <summary>The bytes laid out so far.</summary>
    internal long Bytes => Atomic.Read(in _bytes);

    /// <summary>The packet of a key of hash <paramref name="hash"/>.</summary>
    internal int PacketOf(ulong hash) => Bits == 0 ? 0 : (int)((hash << Depth) >> (64 - Bits));

    /// <summary>The share of the values packet <paramref name="packet"/> takes.</summary>
    internal HashShare ShareOf(int packet) => new HashShare((Prefix << Bits) | (uint)packet, Depth + Bits);

    /// <summary>Counts groups laid out, and their bytes.</summary>
    internal void Laid(long groups, long bytes)
    {
        Atomic.Add(ref _groups, groups);
        Atomic.Add(ref _bytes, bytes);
    }

    /// <summary>The queue the pages of packet <paramref name="packet"/> go to, every lane's.</summary>
    internal Spool PagesOf(int packet)
    {
        lock (_gate)
        {
            return _pages[packet] ??= _work.NewSpool();
        }
    }

    /// <summary>The queue for a chunk of packet <paramref name="packet"/> that no page holds: one of its own, or its pages would mix with those of other lanes.</summary>
    internal Spool NewLarge(int packet)
    {
        if (IsInOrder)
        {
            return PagesOf(packet);
        }

        Spool spool = _work.NewSpool();
        lock (_gate)
        {
            (_large[packet] ??= []).Add(spool);
        }

        return spool;
    }

    /// <summary>What packet <paramref name="packet"/> holds: its pages, then the chunks that have a queue each.</summary>
    internal (Spool? Pages, IReadOnlyList<Spool> Large) Of(int packet)
    {
        lock (_gate)
        {
            return (_pages[packet], (IReadOnlyList<Spool>?)_large[packet] ?? []);
        }
    }

    /// <summary>The bytes of packet <paramref name="packet"/>, wherever they are.</summary>
    internal long BytesOf(int packet)
    {
        (Spool? pages, IReadOnlyList<Spool> large) = Of(packet);
        long bytes = pages?.Used ?? 0;
        foreach (Spool spool in large)
        {
            bytes += spool.Used;
        }

        return bytes;
    }

    /// <summary>Lets go of packet <paramref name="packet"/>, merged or read no more.</summary>
    internal void LetGo(int packet)
    {
        (Spool? pages, IReadOnlyList<Spool> large) = Of(packet);
        pages?.Dispose();
        foreach (Spool spool in large)
        {
            spool.Dispose();
        }
    }
}

/// <summary>
/// Where the lanes of a pass lay their groups out: packets that the first to need them settles for all, by key, or by value
/// where a few groups have many distinct values.
/// </summary>
internal sealed class PassPackets(Work work)
{
    private readonly Lock _gate = new Lock();
    private Packets? _settled;

    /// <summary>The packets, once they are settled.</summary>
    internal Packets? Settled
    {
        get
        {
            lock (_gate)
            {
                return _settled;
            }
        }
    }

    /// <summary>The packets, settled now for <paramref name="table"/> if they were not.</summary>
    internal Packets For(AggregationPartition table)
    {
        lock (_gate)
        {
            return _settled ??= table.CountsByValue ? ByValue(table.Keys is null) : new Packets(work, Packets.DeeperBits);
        }
    }

    /// <summary>The packets, settled now if they were not, for tables that go there each time they outgrow a cache: as many as make each fit in one.</summary>
    internal Packets TakeMany(AggregationPartition table)
    {
        lock (_gate)
        {
            return _settled ??= table.CountsByValue ? ByValue(table.Keys is null) : new Packets(work, ManyBits, part: table.Keys!.WidestPart(ValuesPerPacket << ManyBits));
        }
    }

    // 128 packets: each of a table's chunks is a few KiB then, and a packet of ten million groups eighty thousand of them.
    private const int ManyBits = 7;

    /// <summary>The values of a column for each packet, at least, among the first groups of a table, for the packets to be cut by it.</summary>
    private const int ValuesPerPacket = 64;

    /// <summary>The tables the lanes fold their rows into together; null while each has its own.</summary>
    internal RunTables? Together => Volatile.Read(ref _together);

    private RunTables? _together;

    /// <summary>The tables of <see cref="Together"/>, the caller's from now on.</summary>
    internal RunTables? TakeTogether() => Interlocked.Exchange(ref _together, null);

    /// <summary>
    /// The lanes fold together from now on, into a table for each run of the values of <paramref name="table"/>'s key: unless the
    /// memory had a lane lay its groups out in other packets already.
    /// </summary>
    /// <param name="table">A lane's table.</param>
    /// <param name="isHeavy">Whether a group's state is what takes the memory, and not its place in a table.</param>
    internal void FoldTogether(AggregationPartition table, bool isHeavy)
    {
        lock (_gate)
        {
            if (_settled is null && table.Keys!.ValueSpan is { } known)
            {
                _settled = new Packets(work, RunTables.Of(known.Least, known.Span, isHeavy));
                Volatile.Write(ref _together, new RunTables(table.Alike(), _settled));
            }
        }
    }

    /// <summary>
    /// The tables of <paramref name="sections"/> sections of the rows none of whose groups has a row in another: a packet each, which
    /// nothing is merged into.
    /// </summary>
    internal RunTables FoldApart(AggregationPartition table, int sections)
    {
        lock (_gate)
        {
            _settled = new Packets(work, System.Numerics.BitOperations.Log2((uint)Math.Max(1, sections - 1)) + 1);
            RunTables apart = new RunTables(table.Alike(), _settled, sections);
            Volatile.Write(ref _together, apart);
            return apart;
        }
    }

    /// <summary>Settles <paramref name="packets"/>, when none were.</summary>
    internal Packets Settle(Packets packets)
    {
        lock (_gate)
        {
            return _settled ??= packets;
        }
    }

    /// <summary>Whether the packets are by value, settled now if they were not: a lane is about to lay its values by part.</summary>
    internal bool TakeByValue()
    {
        lock (_gate)
        {
            return (_settled ??= ByValue(isOne: false)).ByValue;
        }
    }

    // As many as the parts laid pairs are in, one of which is then written in its groups' order; of one group's values, fewer.
    private Packets ByValue(bool isOne) => new Packets(work, isOne ? Packets.DeeperBits : LaidPairs<int>.PartBits, byValue: true);
}

/// <summary>
/// The span of an integer key's values, from <see cref="Least"/> on, cut in runs of 2^<see cref="Shift"/> of them: a table of a
/// run numbers its groups by value, with no hash and no probe. The last packet is what lies past the span, a null's group too.
/// </summary>
internal sealed record ValueRuns(long Least, ulong Span, int Shift)
{
    /// <summary>The values of a run whose table a private cache holds, as a power of two: 65 536.</summary>
    internal const int CachedShift = 16;

    /// <summary>The runs, and the packet past them.</summary>
    internal int Count { get; } = checked((int)((Span + (1UL << Shift) - 1) >> Shift) + 1);

    /// <summary>The packet of the value <paramref name="number"/> past the least.</summary>
    internal int RunOf(ulong number) => number < Span ? (int)(number >> Shift) : Count - 1;
}

/// <summary>
/// The values whose hash begins by <see cref="Prefix"/> over <see cref="Bits"/> bits: a share of the distinct values of a
/// group, counted apart from the others, the group's count the sum of its shares'.
/// </summary>
internal readonly record struct HashShare(long Prefix, int Bits)
{
    /// <summary>Every value there is.</summary>
    internal static HashShare All => default;

    /// <summary>Whether the share holds a value of hash <paramref name="hash"/>.</summary>
    internal bool Holds(ulong hash) => Bits == 0 || (long)(hash >> (64 - Bits)) == Prefix;
}

/// <summary>
/// Lays the groups of a table out in pages, packet after packet, one page open at a time. It stops where a page is refused,
/// and goes on from there: a layout is resumed as many times as it takes.
/// </summary>
/// <remarks>
/// The groups are listed by packet a window of them at a time, as many as a page has words for: the packets of one window,
/// then those of the next. A table that others merge from where it is has all of its groups listed (<see cref="TryPlace"/>),
/// and is laid out by that list.
/// </remarks>
internal sealed class PacketWriter(AggregationPartition table)
{
    /// <summary>The groups of a chunk at most.</summary>
    internal const int MostGroups = 1_024;

    // A chunk aims at one in this many of a page, which is what the end of a page may waste.
    private const int ChunksPerPage = 16;

    private readonly ChunkPager _whole = new ChunkPager(fills: true);
    private readonly int[] _chosen = new int[MostGroups];
    private Packets? _into;

    // The queue a chunk no page holds goes to, for as long as it does.
    private Spool? _large;

    // A block of each packet the table keeps open from one layout to the next (Keeps), and the packets they are of.
    private ChunkPager?[]? _open;
    private Packets? _openOf;

    // Of those let go of before the layout's end (Close), the one whose last chunk has no block yet, for as long as it has none.
    private ChunkPager? _last;

    // Where the layout is: the packet, the group to look at next; the groups by packet, and where each packet's end: those of a
    // window, up to where they go, or all of them (TryPlace).
    private int _packet;
    private int _next;
    private Block _placed;
    private ScratchBlock<int> _window;
    private ScratchBlock<ushort> _packets;
    private int _windowEnd;
    private int[]? _ends;

    // The packets left out of the layout, taken from the table where it was; null for none.
    private bool[]? _taken;

    // The runs of values the table is read by without a list; null for a table that has one.
    private ValueRuns? _runs;
    private Block<int> _met;

    // The groups chosen: those written, those held; and how many a chunk takes, by what the last one weighed.
    private int _written;
    private int _held;
    private int _aim;

    // A group whose distinct values go in several chunks, and where each aggregate is among them; -1 for none.
    private int _group = -1;
    private bool _fresh;
    private long[]? _cursors;

    /// <summary>
    /// Whether the next layouts leave what they wrote last of each packet in a block of the table's, to go on filling it: for a
    /// table that goes to its packets time and again, which would leave them blocks of a few KiB each.
    /// </summary>
    internal bool Keeps { get; set; }

    /// <summary>What a packet's block is of a page: those of 128 packets are eight pages, what a lane is worth.</summary>
    private const int BlocksPerPage = 16;

    /// <summary>Where the packet is written.</summary>
    private ChunkPager Pager => _last ?? (_open is null ? _whole : _open[_packet] ??= new ChunkPager(fills: true, table.Work!.PageBytes / BlocksPerPage));

    /// <summary>The blocks kept open go to their packets, and none is any more.</summary>
    internal void Flush(in Step step)
    {
        for (int packet = 0; packet < (_open?.Length ?? 0); packet++)
        {
            if (_open![packet] is { } pager && pager != _last)
            {
                pager.Flush(in step, _openOf!.PagesOf(packet));
                pager.LetGo(in step);
            }
        }

        _open = null;
        _openOf = null;
    }

    /// <summary>
    /// A block was refused: those held open go to their packets before the wait for it, and the rest of the layout goes a page at a
    /// time. One page is kept for who lays a state out, whoever does: two layouts of a memory that is full, one of which held a part
    /// of it in its open blocks, each waited for the rest, and the engine went past the budget for them to get on.
    /// </summary>
    private void Close(in Step step)
    {
        if (_open is not null)
        {
            _last = Pager is { HasAside: true } waits ? waits : null;
            Flush(in step);
        }
    }

    /// <summary>The bytes of the blocks held open.</summary>
    private long OpenBytes()
    {
        long bytes = 0;
        foreach (ChunkPager? pager in _open ?? [])
        {
            bytes += pager?.Held ?? 0;
        }

        return bytes;
    }

    /// <summary>Whether a layout stopped halfway.</summary>
    internal bool IsUnderWay => _into is not null;

    /// <summary>
    /// Lays the groups of the table out in <paramref name="into"/>, or goes on with it.
    /// </summary>
    /// <returns><see langword="false"/> when a page is refused, which <paramref name="step"/> then waits for.</returns>
    internal bool Write(in Step step, Packets into)
    {
        if (_into is null)
        {
            Begin(in step, into);
        }

        while (true)
        {
            if (_packet < _into!.Count && Pager is { HasAside: true } waits)
            {
                Spool queue = waits.IsLarge(in step) ? _large ??= _into.NewLarge(_packet) : _into.PagesOf(_packet);
                if (!waits.TryCopyAside(in step, queue))
                {
                    Close(in step);
                    return false;
                }

                _large = null;
                if (waits == _last)
                {
                    waits.Flush(in step, _into.PagesOf(_packet));
                    waits.LetGo(in step);
                    _last = null;
                }
            }

            while (_packet < _into.Count && _taken is { } taken && taken[_packet])
            {
                _packet++;
            }

            if (_packet == _into.Count)
            {
                if (_windowEnd < CountOf(_met, table.Known))
                {
                    PlaceWindow();
                    continue;
                }

                End(in step);
                return true;
            }

            if (_open is not null && _ends is not null && HasNone())
            {
                _packet++;
                continue;
            }

            if (!Pager.TryBegin(in step))
            {
                Close(in step);
                return false;
            }

            if (!NextChunk(in step))
            {
                if (_open is null && _whole.HasPage)
                {
                    _whole.Flush(in step, _into.PagesOf(_packet));
                }

                _packet++;
                _next = 0;
                _written = 0;
                _held = 0;
            }
        }
    }

    /// <summary>Whether the window has no group of the packet, which then needs no block.</summary>
    private bool HasNone() => _group < 0 && _next == 0 && _written == _held && _ends![_packet] == (_packet == 0 ? 0 : _ends[_packet - 1]);

    private void Begin(in Step step, Packets into)
    {
        if (_openOf is not null && _openOf != into)
        {
            Flush(in step);
        }

        if (Keeps && _open is null)
        {
            _open = new ChunkPager?[into.Count];
            _openOf = into;
        }

        _into = into;
        _packet = 0;
        _next = 0;
        _written = 0;
        _held = 0;
        _aim = 64;
        _met = table.ToLayOut();
        if (into.ByValue && table.Keys is { } keys)
        {
            NoteGroups(into, keys);
        }

        _taken = table.Held?.Leave();
        _pageGroups = step.Space.Work.PageBytes / sizeof(int);
        _windowEnd = 0;
        if (_ends is not null || into.ByValue || into.Count == 1)
        {
            // Listed already, or read in the order they lie.
            _windowEnd = CountOf(_met, table.Known);
        }
        else
        {
            _packet = into.Count;
        }
    }

    /// <summary>Notes the groups of the table, which stays where it is, among those of <paramref name="into"/>, packets by value.</summary>
    internal void Note(Packets into)
    {
        if (table.Keys is { } keys)
        {
            _met = default;
            NoteGroups(into, keys);
        }
    }

    private void NoteGroups(Packets into, GroupKeys keys)
    {
        Span<int> groups = stackalloc int[64];
        Span<ulong> hashes = stackalloc ulong[64];
        int count = CountOf(_met, table.Known);
        for (int from = 0; from < count; from += groups.Length)
        {
            int some = Math.Min(groups.Length, count - from);
            for (int i = 0; i < some; i++)
            {
                groups[i] = _met.IsDefault ? from + i : _met[from + i];
            }

            keys.Hashes(groups[..some], hashes[..some]);
            into.Meets(hashes[..some]);
        }
    }

    // The groups of a window: a page of their numbers.
    private int _pageGroups;

    private static int CountOf(Block<int> met, int known) => met.IsDefault ? known : met.Length;

    /// <summary>Lists the next window of the groups by packet.</summary>
    private void PlaceWindow()
    {
        int from = _windowEnd;
        _windowEnd = Math.Min(CountOf(_met, table.Known), from + _pageGroups);
        Scratch.Grow(ref _window, _windowEnd - from);
        Scratch.Grow(ref _packets, _windowEnd - from);
        _ends = Place(_into!, from, _window.AsSpan(0, _windowEnd - from), _packets.AsSpan(0, _windowEnd - from));
        _packet = 0;
        _next = 0;
    }

    /// <summary>
    /// The groups of packet <paramref name="packet"/>, of a table whose groups were listed by packet (<see cref="TryPlace"/>):
    /// none once it was laid out. For who holds its space.
    /// </summary>
    /// <param name="packet">The packet.</param>
    /// <param name="scratch">Where a table that numbers its values whole writes them, which are in no list.</param>
    internal ReadOnlySpan<int> GroupsOf(int packet, ref ScratchBlock<int> scratch)
    {
        if (_ends is not { } ends)
        {
            return _runs is { } runs && table.Keys!.MetIn(runs, packet, ref scratch) is > 0 and int met ? scratch.AsSpan(0, met) : default;
        }

        int from = packet == 0 ? 0 : ends[packet - 1];
        return MemoryMarshal.Cast<byte, int>(table.Bytes(_placed))[from..ends[packet]];
    }

    private void End(in Step step)
    {
        _whole.LetGo(in step);
        if (!Keeps)
        {
            Flush(in step);
        }

        step.Space.LeftOpen = OpenBytes();
        step.Return(ref _placed);
        Scratch.Return(ref _window);
        Scratch.Return(ref _packets);
        Blocks.Return(_met);
        _met = default;
        _ends = null;
        _runs = null;
        _taken = null;
        _into = null;
        table.Emptied();
    }

    /// <summary>Lists the groups of the table by packet of <paramref name="into"/>, if there is room for the list now.</summary>
    internal bool TryPlace(in Step step, Packets into)
    {
        int count = table.Known;
        if (count == 0)
        {
            _ends = new int[into.Count];
            return true;
        }

        // The packet of each group beside the list, for as long as it is made.
        if (!step.TryRent(count * sizeof(int), out _placed) || !step.TryRent(count * sizeof(ushort), out Block packets))
        {
            step.Return(ref _placed);
            return false;
        }

        _ends = Place(into, 0, MemoryMarshal.Cast<byte, int>(step.Span(_placed)), MemoryMarshal.Cast<byte, ushort>(step.Span(packets)));
        step.Return(ref packets);
        return true;
    }

    /// <summary>
    /// Puts as many groups as <paramref name="placed"/> holds, from the one at <paramref name="first"/> on, there, packet after
    /// packet: where each packet's end. <paramref name="packets"/> is told the packet of each.
    /// </summary>
    private int[] Place(Packets into, int first, Span<int> placed, Span<ushort> packets)
    {
        ReadOnlySpan<int> met = _met.IsDefault ? default : _met.AsSpan();
        int[] ends = new int[into.Count];
        Span<int> numbers = stackalloc int[GroupKeys.HashedAtOnce];
        Span<int> some = stackalloc int[GroupKeys.HashedAtOnce];
        for (int from = 0; from < placed.Length; from += GroupKeys.HashedAtOnce)
        {
            ReadOnlySpan<int> groups = GroupsFrom(first + from, first + placed.Length, met, numbers);
            table.Keys!.PacketsOf(groups, into, some);
            for (int i = 0; i < groups.Length; i++)
            {
                packets[from + i] = (ushort)some[i];
                ends[some[i]]++;
            }
        }

        // Where each packet begins, which its groups then move to its end.
        int start = 0;
        for (int packet = 0; packet < ends.Length; packet++)
        {
            (ends[packet], start) = (start, start + ends[packet]);
        }

        for (int i = 0; i < placed.Length; i++)
        {
            placed[ends[packets[i]]++] = met.IsEmpty ? first + i : met[first + i];
        }

        return ends;
    }

    /// <summary>The next groups from the one at <paramref name="from"/>, as many as are hashed at once: of <paramref name="met"/>, or of every one.</summary>
    private static ReadOnlySpan<int> GroupsFrom(int from, int until, ReadOnlySpan<int> met, Span<int> numbers)
    {
        int read = Math.Min(numbers.Length, until - from);
        if (!met.IsEmpty)
        {
            return met.Slice(from, read);
        }

        for (int i = 0; i < read; i++)
        {
            numbers[i] = from + i;
        }

        return numbers[..read];
    }

    /// <summary>
    /// Whether the table needs no list to be read by run of <paramref name="into"/>: it numbers its values whole.
    /// </summary>
    internal bool TryRuns(Packets into)
    {
        ScratchBlock<int> none = default;
        _runs = into.Runs is { } runs && table.Keys!.MetIn(runs, runs.Count - 1, ref none) >= 0 ? into.Runs : null;
        Scratch.Return(ref none);
        return _runs is not null;
    }

    /// <summary>Writes the next chunk of the packet; false past the last.</summary>
    private bool NextChunk(in Step step)
    {
        Packets into = _into!;
        if (into.ByValue)
        {
            return NextShare(in step);
        }

        if (_group >= 0)
        {
            WriteSome(in step, HashShare.All);
            return true;
        }

        if (_written == _held)
        {
            _held = Choose(in step, MostGroups);
            _written = 0;
            if (_held == 0)
            {
                return false;
            }
        }

        ReadOnlySpan<int> groups = _chosen.AsSpan(_written, Math.Min(_aim, _held - _written));
        int target = step.Space.Work.PageBytes / (_open is null ? ChunksPerPage : 2 * BlocksPerPage);
        int light = table.FirstHeavy(groups, target);
        if (light == 0)
        {
            // A group of many distinct values goes alone, a chunk of them after the other.
            _written++;
            BeginGroup(groups[0]);
            WriteSome(in step, HashShare.All);
            return true;
        }

        groups = groups[..light];
        _written += light;
        table.WriteChunk(groups, Pager.Buffer);
        int length = EndChunk(in step, groups.Length);
        _aim = (int)Math.Clamp((long)groups.Length * target / Math.Max(1, length), 1, MostGroups);
        return true;
    }

    /// <summary>The next chunk of a share of the values of every group, one group after the other.</summary>
    private bool NextShare(in Step step)
    {
        if (_group < 0)
        {
            int count = !_met.IsDefault ? _met.Length : table.Known;
            if (_next == count)
            {
                return false;
            }

            if (_next == 0)
            {
                table.BeginShare(_into!.ShareOf(_packet));
            }

            BeginGroup(_met.IsDefault ? _next : _met[_next]);
            _next++;
        }

        WriteSome(in step, _into!.ShareOf(_packet));
        return true;
    }

    private void BeginGroup(int group)
    {
        _group = group;
        _fresh = true;
        _cursors ??= new long[table.Slots.Length];
        _cursors.AsSpan().Clear();
    }

    /// <summary>One chunk of the group whose values go in several: what is left of them, a page's part at most.</summary>
    private void WriteSome(in Step step, HashShare share)
    {
        bool states = _fresh && (_into!.ByValue ? _packet == 0 && table.Held is not { StatesTaken: true } : true);
        if (!table.WriteSome(_group, Pager.Buffer, share, states, step.Space.Work.PageBytes / 2, _cursors!))
        {
            _group = -1;
        }

        _fresh = false;

        EndChunk(in step, 1);
    }

    /// <summary>The next groups of the packet, as many as <paramref name="most"/>.</summary>
    private int Choose(in Step step, int most)
    {
        if (_ends is { } ends)
        {
            int from = (_packet == 0 ? 0 : ends[_packet - 1]) + _next;
            int count = Math.Min(most, ends[_packet] - from);
            ReadOnlySpan<int> placed = _placed.IsEmpty ? _window.AsSpan() : MemoryMarshal.Cast<byte, int>(step.Span(_placed));
            placed.Slice(from, count).CopyTo(_chosen);
            _next += count;
            return count;
        }

        // One packet: the groups as they lie, or as their reader has them.
        int chosen = Math.Min(most, CountOf(_met, table.Known) - _next);
        for (int i = 0; i < chosen; i++)
        {
            _chosen[i] = _met.IsDefault ? _next + i : _met[_next + i];
        }

        _next += chosen;
        return chosen;
    }

    /// <summary>The chunk is written: in the page, or aside when that has no room for it. Its length.</summary>
    private int EndChunk(in Step step, int groups)
    {
        int length = Pager.End(in step, _into!.PagesOf(_packet), groups);
        _into.Laid(groups, length);
        return length;
    }
}
