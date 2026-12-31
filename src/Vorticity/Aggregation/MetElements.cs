using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Vorticity.Buffers;

namespace Vorticity.Aggregating;

/// <summary>
/// The elements of paths a batch has met, each with its hash and its number in a <see cref="PrefixTable"/>, found by what
/// names it in the batch: the view of its text or the bits of its number (<see cref="PrefixList.Name"/>), one a list of the
/// key. A dictionary's values decoded share their views: a function met a thousand times in a batch has its bytes read,
/// composed, hashed and compared once.
/// </summary>
/// <remarks>
/// An open-addressing table, half full at most: past what it holds, a batch's other elements are numbered by their bytes at
/// every place. An entry is of the batch it was met in, whose buffers its view names: a free slot to the next.
/// </remarks>
internal sealed class MetElements(int lists)
{
    private const int FirstSlots = 1 << 11;

    /// <summary>The slots at most, 1 MiB of entries of one list, half of them filled: about what a private cache holds.</summary>
    private const int MostSlots = 1 << 15;

    /// <summary>
    /// The elements a batch has met for the first time before it is judged, and again after as many: past fewer, a batch that
    /// draws from ten thousand elements, each met twenty times by its end, still looks like one that meets none again.
    /// </summary>
    private const int Judged = 1 << 12;

    private ScratchBlock<Entry> _entries;

    // The names of the second and the third list, two an entry; none for a key of one list.
    private ScratchBlock<UInt128> _more;
    private int _shift;
    private uint _batch;
    private int _looked;
    private int _missed;
    private int _filled;
    private bool _off;

    /// <summary>Forgets the elements met: another batch, whose views name other buffers.</summary>
    internal void Next()
    {
        if (_entries.Length == 0)
        {
            Resize(FirstSlots);
        }

        if (++_batch == 0)
        {
            _entries.AsSpan().Clear();
            _batch = 1;
        }

        _looked = 0;
        _missed = 0;
        _filled = 0;
        _off = false;
    }

    /// <summary>
    /// The slot of the element of names <paramref name="first"/>, <paramref name="second"/> and <paramref name="third"/>, and
    /// whether the batch met it; its own from now on otherwise, until <see cref="Set"/> says what it holds. Negative in a
    /// batch that meets few elements twice, whose elements are not looked for.
    /// </summary>
    internal int Slot(UInt128 first, UInt128 second, UInt128 third, out bool met)
    {
        met = false;
        if (_off)
        {
            return -1;
        }

        ulong mixed = Mixed(first);
        if (lists > 1)
        {
            mixed = unchecked(((mixed ^ Mixed(second)) * 0x9E3779B97F4A7C15) ^ Mixed(third));
        }

        mixed = unchecked(mixed * 0xD6E8FEB86659FD93);
        int slot = (int)(mixed >> _shift);
        int mask = _entries.Length - 1;
        Span<Entry> entries = _entries.AsSpan();
        _looked++;
        while (entries[slot].Batch == _batch)
        {
            if (entries[slot].Name == first && (lists == 1 || (_more[2 * slot] == second && _more[(2 * slot) + 1] == third)))
            {
                met = true;
                return slot;
            }

            slot = (slot + 1) & mask;
        }

        _missed++;
        if ((_missed & (Judged - 1)) == 0 && _missed > _looked - (_looked >> 3))
        {
            _off = true;
            return -1;
        }

        if (_filled == _entries.Length / 2)
        {
            if (_entries.Length >= MostSlots)
            {
                return -1;
            }

            // The elements met so far are met anew, a few thousand at most, and the batch judged from here.
            Resize(4 * _entries.Length);
            _filled = 0;
            _looked = 0;
            _missed = 0;
            slot = (int)(mixed >> _shift);
            entries = _entries.AsSpan();
        }

        _filled++;
        entries[slot].Name = first;
        entries[slot].Batch = _batch;
        if (lists > 1)
        {
            _more[2 * slot] = second;
            _more[(2 * slot) + 1] = third;
        }

        return slot;
    }

    /// <summary>The hash and the number of the element <see cref="Slot"/> met at <paramref name="slot"/>.</summary>
    internal (ulong Hash, int Number) At(int slot)
    {
        ref readonly Entry held = ref _entries.AsSpan()[slot];
        return (held.Hash, held.Number);
    }

    /// <summary>What the element whose slot is <paramref name="slot"/> is found with from now on; nothing for a negative slot.</summary>
    internal void Set(int slot, ulong hash, int number)
    {
        if (slot >= 0)
        {
            ref Entry held = ref _entries.AsSpan()[slot];
            held.Hash = hash;
            held.Number = number;
        }
    }

    /// <summary>The number of the element of slot <paramref name="slot"/>, known by <paramref name="was"/> until now; nothing once another took the slot.</summary>
    internal void Renumber(int slot, int was, int number)
    {
        if (slot >= 0 && _entries.AsSpan()[slot] is { } held && held.Batch == _batch && held.Number == was)
        {
            _entries.AsSpan()[slot].Number = number;
        }
    }

    internal void Release()
    {
        Scratch.Return(ref _entries);
        Scratch.Return(ref _more);
    }

    private static ulong Mixed(UInt128 name) => unchecked(((ulong)name * 0x9E3779B97F4A7C15) ^ (ulong)(name >> 64));

    /// <summary>Makes room for <paramref name="slots"/> elements, none met.</summary>
    private void Resize(int slots)
    {
        Scratch.Grow(ref _entries, slots);
        if (lists > 1)
        {
            Scratch.Grow(ref _more, 2 * slots);
        }

        _shift = 64 - BitOperations.Log2((uint)_entries.Length);
    }

    /// <summary>An element: its name in the first list, its hash and its number, and the batch that met it.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 32)]
    private struct Entry
    {
        internal UInt128 Name;
        internal ulong Hash;
        internal int Number;
        internal uint Batch;
    }
}
