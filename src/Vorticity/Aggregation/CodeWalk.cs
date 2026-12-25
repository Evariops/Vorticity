using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Vorticity.Buffers;

namespace Vorticity.Aggregating;

/// <summary>
/// The rows of a block of codes given the groups of their codes, eight a step with AVX2, up to a step that holds a selected
/// row whose code, or the null, has no group yet: the caller takes those rows one at a time, making the groups they miss in
/// their order, and the walk goes on past them. Without AVX2, or where few rows are selected, the caller takes them all.
/// A row not selected is given a number of no meaning.
/// </summary>
/// <remarks>
/// Once a dictionary's codes are met, which its first batch does, a row at a time asked the same three answers of each row:
/// selected, not null, its group known. Two million rows of a Parquet file counted by a text of 200 values took 8.8 ms so,
/// and 5.9 with the walk (2026-12-25).
/// </remarks>
internal ref struct CodeWalk
{
    /// <summary>The rows of a step.</summary>
    private const int Step = 8;

    /// <summary>
    /// The most rows left to the caller at once: a dictionary met for the first time, thousands of values long, misses at
    /// each step, and the rows left double from one miss to the next so that few gathers go for nothing.
    /// </summary>
    private const int LongestLeft = 512;

    private readonly ReadOnlySpan<uint> _codes;
    private readonly ReadOnlySpan<int> _codeGroups;
    private readonly ReadOnlySpan<ulong> _present;
    private readonly ReadOnlySpan<ulong> _selection;
    private readonly Block<int> _rowGroups;
    private readonly int _rows;
    private readonly bool _gathers;
    private int _row;
    private int _left;

    /// <param name="codes">The code of each row; a null row's says nothing.</param>
    /// <param name="codeGroups">The group of each code, -1 for none yet, which the caller fills as it makes them.</param>
    /// <param name="present">The rows' validity, empty when none is null.</param>
    /// <param name="selection">The rows selected, empty for all.</param>
    /// <param name="rows">The rows of the block.</param>
    /// <param name="rowGroups">The group of each row.</param>
    internal CodeWalk(
        ReadOnlySpan<uint> codes, ReadOnlySpan<int> codeGroups, ReadOnlySpan<ulong> present, ReadOnlySpan<ulong> selection, int rows, Block<int> rowGroups)
    {
        _codes = codes;
        _codeGroups = codeGroups;
        _present = present;
        _selection = selection;
        _rows = rows;
        _rowGroups = rowGroups;
        _left = Step;
        _gathers = Avx2.IsSupported && codes.Length >= rows && rowGroups.Length >= rows && codeGroups.Length > 0
            && (selection.IsEmpty || RowMasks.Count(selection, 0, rows) >= rows / 4);
    }

    /// <summary>Gives the rows ahead their groups, up to the next the caller takes: <paramref name="start"/> to <paramref name="end"/>.</summary>
    /// <param name="nullGroup">The null's group, -1 for none yet.</param>
    /// <param name="start">The first row left to the caller, a multiple of eight.</param>
    /// <param name="end">The end of the rows left to the caller.</param>
    /// <returns>False when every row has its group.</returns>
    internal bool Next(int nullGroup, out int start, out int end)
    {
        start = _row;
        end = _rows;
        if (_gathers)
        {
            start = Gathered(nullGroup, start);
            _left = start > _row ? Step : Math.Min(2 * _left, LongestLeft);
            end = Math.Min(start + _left, _rows);
        }

        _row = end;
        return start < _rows;
    }

    /// <summary>The steps from <paramref name="row"/> whose selected rows all have a group.</summary>
    /// <returns>The first row of the step that ends them, or of the last rows, fewer than a step.</returns>
    private readonly unsafe int Gathered(int nullGroup, int row)
    {
        ref uint code = ref MemoryMarshal.GetReference(_codes);
        ref int into = ref _rowGroups.GetReference();
        Vector256<uint> last = Vector256.Create((uint)_codeGroups.Length - 1);
        Vector256<int> bits = Vector256.Create(1, 2, 4, 8, 16, 32, 64, 128);
        Vector256<int> nulls = Vector256.Create(nullGroup);
        fixed (int* groups = _codeGroups)
        {
            for (; row <= _rows - Step; row += Step)
            {
                Vector256<uint> codes = Vector256.LoadUnsafe(ref code, (nuint)row);
                Vector256<int> known = Vector256<int>.AllBitsSet;
                if (!_present.IsEmpty)
                {
                    // A null row's code says nothing, and may lie past the dictionary: it reads the first entry instead.
                    known = Vector256.Equals(Vector256.Create((int)Eight(_present, row)) & bits, bits);
                    codes &= known.AsUInt32();
                }

                // A code past the dictionary, which a verified block has none of, is left to the caller's checked read.
                Vector256<uint> within = Vector256.Min(codes, last);
                Vector256<int> found = Vector256.ConditionalSelect(known, Avx2.GatherVector256(groups, within.AsInt32(), 4), nulls);
                uint missed = (found | ~Vector256.Equals(within, codes).AsInt32()).ExtractMostSignificantBits();
                if (missed != 0 && (_selection.IsEmpty || (missed & Eight(_selection, row)) != 0))
                {
                    break;
                }

                found.StoreUnsafe(ref into, (nuint)row);
            }
        }

        return row;
    }

    /// <summary>The bits of eight rows from <paramref name="row"/>, a multiple of eight; none past the last word.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Eight(ReadOnlySpan<ulong> words, int row) =>
        (uint)(row >> 6) < (uint)words.Length ? (byte)(words[row >> 6] >> (row & 63)) : 0u;
}
