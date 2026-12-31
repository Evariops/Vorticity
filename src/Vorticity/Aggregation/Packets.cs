using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>
/// The groups that lanes laid out in pages, cut in packets that each merge apart: by the bits of their keys' hash, so that a
/// key is in one packet whichever lane met it; or, for the distinct values of a few groups too large to be held whole, by
/// the bits of the values' hash, one share of every group in each.
/// </summary>
/// <remarks>
/// A page holds whole chunks, each the keys then the states of a few groups (<see cref="AggregationPartition.WriteChunk"/>).
/// A chunk no page holds has a queue of its own.
/// </remarks>
internal sealed class Packets
{
    /// <summary>The bits a packet that outgrows the memory is cut by again: 16 packets of it.</summary>
    internal const int DeeperBits = 4;

    /// <summary>The bytes before a chunk: its length, and how many groups it holds.</summary>
    internal const int ChunkHead = 2 * sizeof(int);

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
    internal Packets(Work work, int bits, int depth = 0, long prefix = 0, bool byValue = false, bool isInOrder = false)
    {
        _work = work;
        Bits = bits;
        Depth = depth;
        Prefix = prefix;
        ByValue = byValue;
        IsInOrder = isInOrder;
        _pages = new Spool?[1 << bits];
        _large = new List<Spool>?[1 << bits];
    }

    /// <summary>Packets of the groups of an integer key whose values lie side by side, each a run of <paramref name="runs"/>.</summary>
    internal Packets(Work work, ValueRuns runs)
    {
        _work = work;
        Runs = runs;
        _pages = new Spool?[runs.Count];
        _large = new List<Spool>?[runs.Count];
    }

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
/// The span of an integer key's values, from <see cref="Least"/> on, cut in runs of 2^<see cref="Shift"/> of them: a table of a
/// run numbers its groups by value, with no hash and no probe. The last packet is what lies past the span, a null's group too.
/// </summary>
internal sealed record ValueRuns(long Least, ulong Span, int Shift)
{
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
/// The groups of a packet come from a list of them all by packet when there is room for one, a word of 32 bits a group; and
/// from reading the hashes of every group again for each packet when there is none, which needs no memory at all.
/// </remarks>
internal sealed class PacketWriter(AggregationPartition table)
{
    /// <summary>The groups of a chunk at most.</summary>
    internal const int MostGroups = 1_024;

    // A chunk aims at one in this many of a page, which is what the end of a page may waste.
    private const int ChunksPerPage = 16;

    private readonly SpillBuffer _buffer = new SpillBuffer();
    private readonly int[] _chosen = new int[MostGroups];
    private Packets? _into;

    // The page being filled, and a chunk aside that waits for one, copied up to where.
    private Block _page;
    private int _used;
    private bool _waits;
    private int _groupsAside;
    private int _copied;
    private Spool? _large;

    // Where the layout is: the packet, the group to look at next, the groups by packet and where each packet's end.
    private int _packet;
    private int _next;
    private Block _placed;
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
            if (_waits && !CopyAside(in step))
            {
                return false;
            }

            while (_packet < _into!.Count && _taken is { } taken && taken[_packet])
            {
                _packet++;
            }

            if (_packet == _into.Count)
            {
                End(in step);
                return true;
            }

            if (_page.IsEmpty && !step.TryRentPage(out _page))
            {
                return false;
            }

            if (!NextChunk(in step))
            {
                SetAside(in step);
                _packet++;
                _next = 0;
                _written = 0;
                _held = 0;
            }
        }
    }

    private void Begin(in Step step, Packets into)
    {
        _into = into;
        _packet = 0;
        _next = 0;
        _written = 0;
        _held = 0;
        _aim = 64;
        _met = table.ToLayOut();
        _taken = table.Held?.Leave();
        if (_ends is null && into.Count > 1 && !into.ByValue && table.Known > MostGroups)
        {
            _ = TryPlace(in step, into);
        }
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
        step.Return(ref _page);
        step.Return(ref _placed);
        Blocks.Return(_met);
        _met = default;
        _ends = null;
        _runs = null;
        _taken = null;
        _buffer.Release();
        _into = null;
        table.Emptied();
    }

    /// <summary>Lists the groups of the table by packet of <paramref name="into"/>, if there is room for the list now.</summary>
    internal bool TryPlace(in Step step, Packets into)
    {
        ReadOnlySpan<int> met = _met.IsDefault ? default : _met.AsSpan();
        int count = _met.IsDefault ? table.Known : met.Length;
        int[] ends = new int[into.Count];
        if (count == 0)
        {
            _ends = ends;
            return true;
        }

        if (!step.TryRentSpare((long)count * sizeof(int), out _placed))
        {
            return false;
        }

        Span<int> numbers = stackalloc int[GroupKeys.HashedAtOnce];
        Span<int> packets = stackalloc int[GroupKeys.HashedAtOnce];
        for (int from = 0; from < count; from += GroupKeys.HashedAtOnce)
        {
            ReadOnlySpan<int> groups = GroupsFrom(from, count, met, numbers);
            table.Keys!.PacketsOf(groups, into, packets);
            foreach (int packet in packets[..groups.Length])
            {
                ends[packet]++;
            }
        }

        // Where each packet begins, which its groups then move to its end.
        int start = 0;
        for (int packet = 0; packet < ends.Length; packet++)
        {
            (ends[packet], start) = (start, start + ends[packet]);
        }

        Span<int> placed = MemoryMarshal.Cast<byte, int>(step.Span(_placed));
        for (int from = 0; from < count; from += GroupKeys.HashedAtOnce)
        {
            ReadOnlySpan<int> groups = GroupsFrom(from, count, met, numbers);
            table.Keys!.PacketsOf(groups, into, packets);
            for (int i = 0; i < groups.Length; i++)
            {
                placed[ends[packets[i]]++] = groups[i];
            }
        }

        _ends = ends;
        return true;
    }

    /// <summary>The next groups from the one at <paramref name="from"/>, as many as are hashed at once: of <paramref name="met"/>, or of every one.</summary>
    private static ReadOnlySpan<int> GroupsFrom(int from, int count, ReadOnlySpan<int> met, Span<int> numbers)
    {
        int read = Math.Min(numbers.Length, count - from);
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
        int light = table.FirstHeavy(groups, step.Space.Work.PageBytes / ChunksPerPage);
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
        BeginChunk(in step);
        table.WriteChunk(groups, _buffer);
        int length = EndChunk(in step, groups.Length);
        _aim = (int)Math.Clamp((long)groups.Length * (step.Space.Work.PageBytes / ChunksPerPage) / Math.Max(1, length), 1, MostGroups);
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
        BeginChunk(in step);
        bool states = _fresh && (_packet == 0 || !_into!.ByValue);
        if (!table.WriteSome(_group, _buffer, share, states, step.Space.Work.PageBytes / 2, _cursors!))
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
            MemoryMarshal.Cast<byte, int>(step.Span(_placed)).Slice(from, count).CopyTo(_chosen);
            _next += count;
            return count;
        }

        Packets into = _into!;
        int all = _met.IsDefault ? table.Known : _met.Length;
        int chosen = 0;
        if (into.Count == 1)
        {
            chosen = Math.Min(most, all - _next);
            for (int i = 0; i < chosen; i++)
            {
                _chosen[i] = _met.IsDefault ? _next + i : _met[_next + i];
            }

            _next += chosen;
            return chosen;
        }

        Span<int> groups = stackalloc int[GroupKeys.HashedAtOnce];
        Span<int> packets = stackalloc int[GroupKeys.HashedAtOnce];
        while (chosen < most && _next < all)
        {
            // Never more than there is room to choose.
            int read = Math.Min(Math.Min(groups.Length, most - chosen), all - _next);
            for (int i = 0; i < read; i++)
            {
                groups[i] = _met.IsDefault ? _next + i : _met[_next + i];
            }

            table.Keys!.PacketsOf(groups[..read], into, packets);
            for (int i = 0; i < read; i++)
            {
                if (packets[i] == _packet)
                {
                    _chosen[chosen++] = groups[i];
                }
            }

            _next += read;
        }

        return chosen;
    }

    private void BeginChunk(in Step step)
    {
        _buffer.Begin(step.Space.ArrayOf(_page), Math.Min(_page.Length, _used + Packets.ChunkHead));
    }

    /// <summary>The chunk is written: in the page, or aside when the page has no room for it. Its length.</summary>
    private int EndChunk(in Step step, int groups)
    {
        int length = _buffer.Length;
        _into!.Laid(groups, length);
        if (!_buffer.IsAside && _used + Packets.ChunkHead <= _page.Length)
        {
            WriteHead(step.Span(_page)[_used..], length, groups);
            _used += Packets.ChunkHead + length;
            return length;
        }

        _waits = true;
        _groupsAside = groups;
        _copied = 0;
        return length;
    }

    private static void WriteHead(Span<byte> at, int length, int groups)
    {
        MemoryMarshal.Write(at, length);
        MemoryMarshal.Write(at[sizeof(int)..], groups);
    }

    /// <summary>
    /// Copies the chunk aside to the next page; or, when none holds it, over as many as it takes, in a queue of its own.
    /// </summary>
    private bool CopyAside(in Step step)
    {
        ReadOnlySpan<byte> chunk = _buffer.Chunk;
        bool isLarge = chunk.Length + Packets.ChunkHead > step.Space.Work.PageBytes;
        if (_copied == 0 && _large is null)
        {
            SetAside(in step);
            _large = isLarge ? _into!.NewLarge(_packet) : null;
        }

        while (true)
        {
            if (_page.IsEmpty && !step.TryRentPage(out _page))
            {
                return false;
            }

            Span<byte> page = step.Span(_page);
            int head = _copied == 0 ? Packets.ChunkHead : 0;
            if (head > 0)
            {
                WriteHead(page, chunk.Length, _groupsAside);
            }

            int copied = Math.Min(chunk.Length - _copied, page.Length - head);
            chunk.Slice(_copied, copied).CopyTo(page[head..]);
            _copied += copied;
            _used = head + copied;
            if (_large is null)
            {
                break;
            }

            _large.Add(in step, ref _page, _used);
            _used = 0;
            if (_copied == chunk.Length)
            {
                _large = null;
                break;
            }
        }

        _waits = false;
        return true;
    }

    /// <summary>
    /// The page goes to its packet's queue, if anything is in it. One less than half full goes as a block of its size, when
    /// there is room for one, and stays for the next packet.
    /// </summary>
    private void SetAside(in Step step)
    {
        if (_used == 0)
        {
            return;
        }

        Spool spool = _into!.PagesOf(_packet);
        if (_used <= _page.Length / 2 && step.TryRentSpare(_used, out Block cut))
        {
            step.Span(_page)[.._used].CopyTo(step.Span(cut));
            spool.Add(in step, ref cut, _used);
        }
        else
        {
            spool.Add(in step, ref _page, _used);
        }

        _used = 0;
    }
}
