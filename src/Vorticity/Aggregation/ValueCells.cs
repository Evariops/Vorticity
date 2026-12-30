using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Vorticity.Buffers;

namespace Vorticity.Aggregating;

/// <summary>
/// Cells of 8, 16, 32 or 64 values, where a slot's groups keep their values once they hold more than they do in line: cut
/// one after the other out of blocks the query's memory counts, and given back for the next group that asks for one as long.
/// A cell is known by a number, so that a group holds no reference and the collector has nothing to follow.
/// </summary>
/// <remarks>
/// A block is added for more cells, and none is copied into a larger one: the values of a million groups stay where they are.
/// </remarks>
/// <typeparam name="T">A value, of four bytes at least: a free cell holds the number of the next in its place.</typeparam>
internal sealed class ValueCells<T>
    where T : unmanaged
{
    /// <summary>The values of the least cell, and what each larger one is a multiple of.</summary>
    internal const int Least = 8;

    /// <summary>The values of the largest cell.</summary>
    internal const int Most = 64;

    /// <summary>The cells of the least length the first block is cut into, one of the largest: a slot of a few groups takes little.</summary>
    private const int FirstUnits = Most / Least;

    /// <summary>The bits of a cell's number that say where it starts in its block, whose last ones hold as many cells of the least length.</summary>
    private const int UnitBits = 10;

    private const int MostUnits = 1 << UnitBits;

    // The blocks cells are cut from, the last one's units cut so far, and the first free cell of each length, 0 for none.
    private Block<T>[] _blocks = [];
    private int _count;
    private int _cut = MostUnits;
    private FreeCells _free;

    /// <summary>The bytes of the blocks.</summary>
    internal long Bytes { get; private set; }

    /// <summary>The values of the cell that holds <paramref name="values"/> of them, one at least and <see cref="Most"/> at most.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int LengthFor(int values) => Math.Max(Least, (int)BitOperations.RoundUpToPowerOf2((uint)values));

    /// <summary>The first <paramref name="values"/> places of cell <paramref name="cell"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<T> Of(int cell, int values) => _blocks[(cell - 1) >> UnitBits].AsSpan(((cell - 1) & (MostUnits - 1)) * Least, values);

    /// <summary>A cell of <paramref name="length"/> values (<see cref="LengthFor"/>), whatever they were: its number, above 0.</summary>
    /// <exception cref="VortexMemoryException">The query's budget does not grant the block it takes; the cells are as they were.</exception>
    internal int Take(TableArrays account, int length)
    {
        ref int free = ref _free[Class(length)];
        if (free != 0)
        {
            int cell = free;
            free = Next(cell);
            return cell;
        }

        int units = length / Least;
        if (_count == 0 || _cut + units > UnitsOf(_count - 1))
        {
            AddBlock(account);
        }

        int number = ((_count - 1) << UnitBits) + _cut + 1;
        _cut += units;
        return number;
    }

    /// <summary>Cell <paramref name="cell"/>, of <paramref name="length"/> values, left to the next that asks for one as long.</summary>
    internal void Free(int cell, int length)
    {
        ref int free = ref _free[Class(length)];
        Next(cell) = free;
        free = cell;
    }

    /// <summary>Every block given back to <paramref name="account"/>, the cells with them.</summary>
    internal void Release(TableArrays account)
    {
        for (int block = 0; block < _count; block++)
        {
            account.Return(_blocks[block]);
        }

        account.Disown(_blocks);
        _blocks = [];
        _count = 0;
        _cut = MostUnits;
        _free = default;
        Bytes = 0;
    }

    /// <summary>The cells of the least length block <paramref name="block"/> holds: twice the one before's, up to 64 KiB of hashes.</summary>
    private static int UnitsOf(int block) => (int)Math.Min((long)FirstUnits << Math.Min(block, UnitBits), MostUnits);

    private static int Class(int length) => BitOperations.Log2((uint)length / Least);

    /// <summary>The number a free cell holds of the next one free.</summary>
    private ref int Next(int cell) => ref Unsafe.As<T, int>(ref Of(cell, 1)[0]);

    private void AddBlock(TableArrays account)
    {
        Debug.Assert(Unsafe.SizeOf<T>() >= sizeof(int), "A value is as wide as a cell's number.");
        if (_count == _blocks.Length)
        {
            TableArrays.ResizeOwned(account, ref _blocks, Math.Max(4, 2 * _count));
        }

        Block<T> added = account.Rent<T>(UnitsOf(_count) * Least, zeroed: false);

        // What the last block has left, too short for the cell asked, serves shorter ones.
        if (_count > 0)
        {
            for (int left = UnitsOf(_count - 1) - _cut; left > 0;)
            {
                int units = 1 << BitOperations.Log2((uint)left);
                Free(((_count - 1) << UnitBits) + _cut + 1, units * Least);
                _cut += units;
                left -= units;
            }
        }

        _blocks[_count++] = added;
        _cut = 0;
        Bytes += (long)added.Length * Unsafe.SizeOf<T>();
    }

    /// <summary>The first free cell of each length.</summary>
    [InlineArray(4)]
    private struct FreeCells
    {
        private int _first;
    }
}
