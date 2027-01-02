// A group by written on the primitive, as small as one can be and still go to disk: the rows' keys and values in, a total
// and a count a key out. Nothing in it counts memory, waits for any but at a step, or knows whether a page went to disk.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Paging;

namespace Vorticity.Tests.Paging;

/// <summary>A key, and what is known of it: a row holds a value and a count of 1, a group their totals.</summary>
internal readonly record struct KeyTotal(long Key, long Total, long Count);

/// <summary>The groups of a lane, or of a packet: a table of slots over an array of groups, and a page open for each packet.</summary>
internal sealed class TotalsTable : ISpillable
{
    internal const int Packets = 8;
    internal const int RowBytes = 24;
    private const int LeastGroups = 16;

    private readonly Spool[] _packets;
    private readonly int _level;
    private readonly int _pageRows;
    private readonly Block[] _open = new Block[Packets];
    private readonly int[] _filled = new int[Packets];
    private Block _slots;
    private Block _groups;
    private int _count;

    // The groups laid out already, when a layout, or a delivery, stopped for want of a page.
    private int _done;

    internal TotalsTable(Spool[] packets, int level)
    {
        _packets = packets;
        _level = level;
        _pageRows = packets[0].Engine.PageBytes / RowBytes;
    }

    /// <summary>Whether groups went to the packets: those left join them there, and are not whole by themselves.</summary>
    internal bool WentToPages { get; private set; }

    /// <summary>What <see cref="ToPages"/> does first, for the tests of a state that fails.</summary>
    internal Action? OnToPages { get; init; }

    /// <summary>A page a packet and an empty table; false when short of room, to call again at the next step.</summary>
    internal bool TryOpen(in Step step)
    {
        for (int packet = 0; packet < Packets; packet++)
        {
            if (_open[packet].IsEmpty && !step.TryRentPage(out _open[packet]))
            {
                return false;
            }
        }

        return !_slots.IsEmpty || TryGrow(step, LeastGroups);
    }

    /// <summary>Adds the rows from <paramref name="at"/> on; returns the first one there was no room for.</summary>
    internal int Add(in Step step, ReadOnlySpan<KeyTotal> rows, int at)
    {
        while (true)
        {
            Span<int> slots = MemoryMarshal.Cast<byte, int>(step.Span(_slots));
            Span<KeyTotal> groups = MemoryMarshal.Cast<byte, KeyTotal>(step.Span(_groups));
            for (; at < rows.Length; at++)
            {
                KeyTotal row = rows[at];
                int slot = SlotOf(slots, groups, row.Key);
                if (slots[slot] == 0)
                {
                    if (_count == groups.Length)
                    {
                        break;
                    }

                    groups[_count] = new KeyTotal(row.Key, 0, 0);
                    slots[slot] = ++_count;
                }

                ref KeyTotal group = ref groups[slots[slot] - 1];
                group = new KeyTotal(row.Key, group.Total + row.Total, group.Count + row.Count);
            }

            if (at == rows.Length || !TryGrow(step, groups.Length * 2))
            {
                return at;
            }
        }
    }

    /// <inheritdoc/>
    public bool ToPages(in Step step)
    {
        OnToPages?.Invoke();
        WentToPages = true;
        return TryLayOut(step) && TryGrow(step, LeastGroups);
    }

    /// <summary>Copies the groups to the pages of their packets, each page set aside as it fills.</summary>
    internal bool TryLayOut(in Step step)
    {
        for (int packet = 0; packet < Packets; packet++)
        {
            if (_open[packet].IsEmpty && !step.TryRentPage(out _open[packet]))
            {
                return false;
            }
        }

        if (!_groups.IsEmpty)
        {
            Span<KeyTotal> groups = MemoryMarshal.Cast<byte, KeyTotal>(step.Span(_groups));
            while (_done < _count)
            {
                KeyTotal group = groups[_done++];
                int packet = (int)(Hash(group.Key) >> (61 - (3 * _level))) & (Packets - 1);
                MemoryMarshal.Cast<byte, KeyTotal>(step.Span(_open[packet]))[_filled[packet]++] = group;
                if (_filled[packet] == _pageRows)
                {
                    _packets[packet].Add(step, ref _open[packet], _pageRows * RowBytes);
                    _filled[packet] = 0;
                    if (!step.TryRentPage(out _open[packet]))
                    {
                        return false;
                    }
                }
            }
        }

        ReturnTable(step);
        return true;
    }

    /// <summary>The lane is done: the pages begun go to their packets.</summary>
    internal void Close(in Step step)
    {
        for (int packet = 0; packet < Packets; packet++)
        {
            if (_filled[packet] > 0)
            {
                _packets[packet].Add(step, ref _open[packet], _filled[packet] * RowBytes);
                _filled[packet] = 0;
            }

            step.Return(ref _open[packet]);
        }

        ReturnTable(step);
    }

    /// <summary>Hands the groups over, whole, by pages.</summary>
    internal bool TryDeliver(in Step step, Spool result)
    {
        while (_done < _count)
        {
            if (!step.TryRentPage(out Block page))
            {
                return false;
            }

            int rows = Math.Min(_pageRows, _count - _done);
            MemoryMarshal.Cast<byte, KeyTotal>(step.Span(_groups)).Slice(_done, rows).CopyTo(MemoryMarshal.Cast<byte, KeyTotal>(step.Span(page)));
            result.Add(step, ref page, rows * RowBytes);
            _done += rows;
        }

        Close(step);
        return true;
    }

    private static ulong Hash(long key)
    {
        ulong hash = (ulong)key * 0x9E3779B97F4A7C15UL;
        hash ^= hash >> 32;
        return hash * 0xD6E8FEB86659FD93UL;
    }

    private static int SlotOf(ReadOnlySpan<int> slots, ReadOnlySpan<KeyTotal> groups, long key)
    {
        int slot = (int)(Hash(key) >> 20) & (slots.Length - 1);
        while (slots[slot] != 0 && groups[slots[slot] - 1].Key != key)
        {
            slot = (slot + 1) & (slots.Length - 1);
        }

        return slot;
    }

    /// <summary>Two blocks, or none: refused the second, it returns the first, and the next step waits for the room of both.</summary>
    private bool TryGrow(in Step step, int length)
    {
        if (!step.TryRent(length * RowBytes, out Block larger))
        {
            return false;
        }

        if (!step.TryRent(length * 2 * sizeof(int), out Block index))
        {
            step.Return(ref larger);
            return false;
        }

        Span<KeyTotal> groups = MemoryMarshal.Cast<byte, KeyTotal>(step.Span(larger));
        Span<int> slots = MemoryMarshal.Cast<byte, int>(step.Span(index));
        if (_count > 0)
        {
            MemoryMarshal.Cast<byte, KeyTotal>(step.Span(_groups))[.._count].CopyTo(groups);
            for (int group = 0; group < _count; group++)
            {
                slots[SlotOf(slots, groups, groups[group].Key)] = group + 1;
            }
        }

        step.Return(ref _groups);
        step.Return(ref _slots);
        _groups = larger;
        _slots = index;
        return true;
    }

    private void ReturnTable(in Step step)
    {
        step.Return(ref _groups);
        step.Return(ref _slots);
        _count = 0;
        _done = 0;
    }
}

/// <summary>The question: lanes that group their rows, then the packets they left, each merged by itself.</summary>
internal static class TotalsByKey
{
    /// <summary>Groups the rows of <paramref name="lanes"/>, a lane each, into <paramref name="result"/>.</summary>
    internal static async Task RunAsync(Work work, IReadOnlyList<KeyTotal[]> lanes, Spool result, CancellationToken cancellationToken)
    {
        Spool[] packets = NewPackets(work);
        await Task.WhenAll(lanes.Select(rows => Task.Run(() => LaneAsync(work, rows, packets, cancellationToken), cancellationToken)));
        await Task.WhenAll(lanes.Select((_, lane) => Task.Run(
            async () =>
            {
                for (int packet = lane; packet < packets.Length; packet += lanes.Count)
                {
                    await MergeAsync(work, packets[packet], level: 1, result, cancellationToken);
                }
            },
            cancellationToken)));
    }

    /// <summary>Reads what a question delivered, a page at a time.</summary>
    internal static async Task<Dictionary<long, KeyTotal>> ReadAsync(Work work, Spool result, CancellationToken cancellationToken)
    {
        Dictionary<long, KeyTotal> read = [];
        using Workspace space = work.Open(new Nothing());
        while (await result.TakeAsync(space, cancellationToken) is { IsNone: false } page)
        {
            using Step step = await space.StepAsync(cancellationToken);
            foreach (KeyTotal group in MemoryMarshal.Cast<byte, KeyTotal>(step.Span(page.Page)[..page.Used]))
            {
                read.Add(group.Key, group);
            }

            Block done = page.Page;
            step.Return(ref done);
        }

        return read;
    }

    internal static Spool[] NewPackets(Work work) => [.. Enumerable.Range(0, TotalsTable.Packets).Select(_ => work.NewSpool())];

    private static async Task LaneAsync(Work work, KeyTotal[] rows, Spool[] packets, CancellationToken cancellationToken)
    {
        TotalsTable table = new TotalsTable(packets, level: 0);
        using Workspace space = work.Open(table);
        await OpenAsync(space, table, cancellationToken);
        for (int at = 0; at < rows.Length;)
        {
            using Step step = await space.StepAsync(cancellationToken);
            at = table.Add(step, rows.AsSpan(0, Math.Min(rows.Length, at + 1_000)), at);
        }

        await CloseAsync(space, table, cancellationToken);
    }

    private static async Task MergeAsync(Work work, Spool pages, int level, Spool result, CancellationToken cancellationToken)
    {
        if (pages.Count == 0)
        {
            return;
        }

        Spool[] deeper = NewPackets(work);
        TotalsTable table = new TotalsTable(deeper, level);
        using (Workspace space = work.Open(table))
        {
            await OpenAsync(space, table, cancellationToken);
            while (await pages.TakeAsync(space, cancellationToken) is { IsNone: false } page)
            {
                Block input = page.Page;
                for (int at = 0, rows = page.Used / TotalsTable.RowBytes; at < rows;)
                {
                    using Step step = await space.StepAsync(cancellationToken);
                    at = table.Add(step, MemoryMarshal.Cast<byte, KeyTotal>(step.Span(input))[..rows], at);
                    if (at == rows)
                    {
                        step.Return(ref input);
                    }
                }
            }

            for (bool delivered = false; !delivered && !table.WentToPages;)
            {
                using Step step = await space.StepAsync(cancellationToken);
                delivered = !table.WentToPages && table.TryDeliver(step, result);
            }

            if (table.WentToPages)
            {
                await CloseAsync(space, table, cancellationToken);
            }
        }

        foreach (Spool packet in deeper)
        {
            await MergeAsync(work, packet, level + 1, result, cancellationToken);
        }
    }

    internal static async Task OpenAsync(Workspace space, TotalsTable table, CancellationToken cancellationToken)
    {
        for (bool opened = false; !opened;)
        {
            using Step step = await space.StepAsync(cancellationToken);
            opened = table.TryOpen(step);
        }
    }

    internal static async Task CloseAsync(Workspace space, TotalsTable table, CancellationToken cancellationToken)
    {
        for (bool closed = false; !closed;)
        {
            using Step step = await space.StepAsync(cancellationToken);
            closed = table.TryLayOut(step);
            if (closed)
            {
                table.Close(step);
            }
        }
    }

    /// <summary>A reader's state: it holds a page at a time, and has nothing to lay out.</summary>
    internal sealed class Nothing : ISpillable
    {
        public bool ToPages(in Step step) => true;
    }
}
