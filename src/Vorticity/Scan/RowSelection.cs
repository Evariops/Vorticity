using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Vorticity.Scanning;

/// <summary>
/// The row indices a take asks for, sorted and deduplicated once when the scan is built so that
/// everything downstream is a binary search rather than a membership test. The caller's order is
/// not preserved: a scan yields batches in file order, and matching an arbitrary index list would
/// mean buffering the whole result. Splits the list never touches are skipped before any segment is
/// registered; a split it does touch is decoded whole and the wanted rows gathered out of it.
/// </summary>
internal sealed class RowSelection
{
    /// <summary>
    /// The rows: a <c>long[]</c> of the caller's or the selection's own, or the bytes of the block its owner refills
    /// (<see cref="Over"/>). One field for either, of 8 bytes, in an object made for every take; the count says how
    /// many rows it holds.
    /// </summary>
    private readonly Array _rows;

    private int _count;

    private RowSelection(long[] rows)
    {
        _rows = rows;
        _count = rows.Length;
    }

    private RowSelection(Buffers.Block<long> rows)
    {
        _rows = rows.Bytes ?? [];
    }

    /// <summary>How many distinct rows were asked for.</summary>
    internal int Count => _count;

    /// <summary>The range that covers every requested row.</summary>
    internal RowRange Bounds
    {
        get
        {
            ReadOnlySpan<long> rows = Rows;
            return rows.IsEmpty ? RowRange.Empty : new RowRange(rows[0], rows[^1] + 1);
        }
    }

    /// <summary>The rows selected, ascending, whichever holds them.</summary>
    private ReadOnlySpan<long> Rows =>
        _rows is long[] array ? array.AsSpan(0, _count) : Buffers.Block<long>.Over((byte[])_rows, _count).AsSpan();

    /// <summary>
    /// A selection over <paramref name="buffer"/>, which its owner refills and hands back through
    /// <see cref="Reset"/>: the key-ordered scan's one selection per scan rather than per window.
    /// </summary>
    /// <param name="buffer">The rows, a block the caller owns.</param>
    internal static RowSelection Over(Buffers.Block<long> buffer) => new RowSelection(buffer);

    /// <summary>Selects the first <paramref name="count"/> rows of the buffer.</summary>
    /// <param name="count">How many; the caller has sorted, deduplicated and bounded them.</param>
    internal void Reset(int count) => _count = count;

    /// <summary>
    /// The rows of <paramref name="rows"/>, which their owner holds unchanged while the selection is read: kept where they
    /// lie when they ascend, each a row of the file, as the engine's own takes hand them, in an array or in a block of the
    /// pool (<see cref="Buffers.BlockMemory{T}"/>); sorted into a copy of their own otherwise, as <see cref="Create"/> does.
    /// </summary>
    /// <param name="rows">The wanted rows.</param>
    /// <param name="rowCount">The file's row count.</param>
    /// <returns>The compiled selection.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A row is negative or beyond the file.</exception>
    internal static RowSelection Held(ReadOnlyMemory<long> rows, long rowCount)
    {
        if (MemoryMarshal.TryGetArray(rows, out ArraySegment<long> segment) && segment.Offset == 0 && Ascends(rows.Span, rowCount))
        {
            return new RowSelection(segment.Array!) { _count = segment.Count };
        }

        if (MemoryMarshal.TryGetMemoryManager(rows, out Buffers.BlockMemory<long>? block, out int start, out int length)
            && start == 0 && Ascends(rows.Span, rowCount))
        {
            return new RowSelection(block.Block) { _count = length };
        }

        return Create(rows.Span, rowCount);
    }

    /// <summary>Whether <paramref name="rows"/> ascend strictly, each a row of a file of <paramref name="rowCount"/>.</summary>
    internal static bool Ascends(ReadOnlySpan<long> rows, long rowCount)
    {
        if (rows.Length > 0 && (rows[0] < 0 || rows[^1] >= rowCount))
        {
            return false;
        }

        for (int i = 1; i < rows.Length; i++)
        {
            if (rows[i - 1] >= rows[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Sorts and deduplicates <paramref name="rows"/>, rejecting anything out of range.</summary>
    /// <param name="rows">The wanted rows, in any order.</param>
    /// <param name="rowCount">The file's row count.</param>
    /// <returns>The compiled selection.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A row is negative or beyond the file.</exception>
    internal static RowSelection Create(ReadOnlySpan<long> rows, long rowCount)
    {
        if (rows.Length == 0)
        {
            return new RowSelection([]);
        }

        // A list that ascends already, as the fetch of a grouped query's chosen rows hands it, is
        // kept in its order: sorting it again would cost a million rows more than reading them.
        long[] sorted = rows.ToArray();
        int ascending = 1;
        while (ascending < sorted.Length && sorted[ascending - 1] < sorted[ascending])
        {
            ascending++;
        }

        if (ascending < sorted.Length)
        {
            Compute.SpanSort.Sort(sorted);
        }

        int kept = 1;
        CheckRow(sorted[0], rowCount);
        for (int i = 1; i < sorted.Length; i++)
        {
            CheckRow(sorted[i], rowCount);
            if (sorted[i] != sorted[kept - 1])
            {
                sorted[kept++] = sorted[i];
            }
        }

        // The duplicates' slots stay at the end, past the count, rather than cost a second array.
        return new RowSelection(sorted) { _count = kept };
    }

    /// <summary>
    /// The requested rows inside <paramref name="split"/>, rebased to be local to it.
    /// </summary>
    /// <param name="split">The split's row range, in file coordinates.</param>
    /// <param name="destination">Receives the local indices; must hold <see cref="Count"/>.</param>
    /// <returns>How many rows of the split were asked for.</returns>
    internal int LocalIndices(RowRange split, Span<int> destination)
    {
        // The split's rows bounded by two searches, then rebased and narrowed a vector at a time.
        ReadOnlySpan<long> rows = Rows;
        int first = LowerBound(rows, split.Start);
        ReadOnlySpan<long> inside = rows[first..LowerBound(rows, split.End)];
        int count = inside.Length;
        Span<int> into = destination[..count];
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<long> start = Vector256.Create(split.Start);
            ref long from = ref MemoryMarshal.GetReference(inside);
            ref int to = ref MemoryMarshal.GetReference(into);
            for (; i <= count - (2 * Vector256<long>.Count); i += 2 * Vector256<long>.Count)
            {
                Vector256<long> low = Vector256.LoadUnsafe(ref from, (nuint)i) - start;
                Vector256<long> high = Vector256.LoadUnsafe(ref from, (nuint)(i + Vector256<long>.Count)) - start;
                Vector256.Narrow(low, high).StoreUnsafe(ref to, (nuint)i);
            }
        }

        for (; i < count; i++)
        {
            into[i] = (int)(inside[i] - split.Start);
        }

        return count;
    }

    /// <summary>Whether any requested row falls inside <paramref name="split"/>.</summary>
    /// <param name="split">The split's row range.</param>
    internal bool Touches(RowRange split)
    {
        ReadOnlySpan<long> rows = Rows;
        int first = LowerBound(rows, split.Start);
        return first < rows.Length && rows[first] < split.End;
    }

    /// <summary>
    /// How many of <paramref name="rows"/>, ascending and unique, are selected: the two lists merged, from the first
    /// selected row at or past the first of them, where two binary searches a row found the same count.
    /// </summary>
    /// <param name="rows">Rows in file coordinates, in file order.</param>
    internal long CountAmong(ReadOnlySpan<long> rows)
    {
        ReadOnlySpan<long> selected = Rows;
        if (rows.IsEmpty)
        {
            return 0;
        }

        long count = 0;
        int i = LowerBound(selected, rows[0]);
        int j = 0;
        while (i < selected.Length && j < rows.Length)
        {
            long a = selected[i];
            long b = rows[j];
            count += a == b ? 1 : 0;
            i += a <= b ? 1 : 0;
            j += b <= a ? 1 : 0;
        }

        return count;
    }

    /// <summary>How many selected rows fall in <paramref name="split"/>: two binary searches.</summary>
    /// <param name="split">A row range, in file coordinates.</param>
    internal int CountIn(RowRange split)
    {
        ReadOnlySpan<long> rows = Rows;
        return LowerBound(rows, split.End) - LowerBound(rows, split.Start);
    }

    /// <summary>
    /// Whether any requested row falls inside <paramref name="split"/>, for a caller walking its
    /// splits forward: no search, the rows before it stepped over from where the last split left off.
    /// </summary>
    /// <param name="split">The split's row range, at or past every split asked about before it.</param>
    /// <param name="at">
    /// The first requested row at or past the last split asked about, 0 before the first; moved to
    /// the first at or past this one.
    /// </param>
    internal bool Touches(RowRange split, ref int at)
    {
        ReadOnlySpan<long> rows = Rows;
        int first = at;
        while (first < rows.Length && rows[first] < split.Start)
        {
            first++;
        }

        at = first;
        return first < rows.Length && rows[first] < split.End;
    }

    /// <summary>
    /// How many requested rows fall inside <paramref name="split"/>, for a caller walking its splits
    /// forward: no search, the rows before it stepped over from where the last split left off.
    /// </summary>
    /// <param name="split">The split's row range, at or past every split asked about before it.</param>
    /// <param name="at">
    /// The first requested row at or past the last split asked about, 0 before the first; moved to
    /// the first at or past this one.
    /// </param>
    internal int CountIn(RowRange split, ref int at)
    {
        ReadOnlySpan<long> rows = Rows;
        int first = at;
        while (first < rows.Length && rows[first] < split.Start)
        {
            first++;
        }

        at = first;
        int end = first;
        while (end < rows.Length && rows[end] < split.End)
        {
            end++;
        }

        return end - first;
    }

    /// <summary>
    /// How many blocks of <paramref name="blockRows"/> rows, a power of two, the requested rows inside <paramref name="split"/>
    /// fall in, counted no further than <paramref name="most"/>: a search a block, however many rows it holds.
    /// </summary>
    internal int BlocksIn(RowRange split, int blockRows, int most)
    {
        ReadOnlySpan<long> rows = Rows;
        rows = rows[..LowerBound(rows, split.End)];
        int at = LowerBound(rows, split.Start);
        int blocks = 0;
        while (at < rows.Length && blocks < most)
        {
            blocks++;
            long next = (rows[at] & -(long)blockRows) + blockRows;
            at++;
            if (at < rows.Length && rows[at] < next)
            {
                at += LowerBound(rows[at..], next);
            }
        }

        return blocks;
    }

    /// <summary>The first index of <paramref name="rows"/> whose row is at or after <paramref name="row"/>.</summary>
    private static int LowerBound(ReadOnlySpan<long> rows, long row)
    {
        int low = 0;
        int high = rows.Length;
        while (low < high)
        {
            int mid = (int)(((uint)low + (uint)high) >> 1);
            if (rows[mid] < row)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    private static void CheckRow(long row, long rowCount)
    {
        if (row < 0 || row >= rowCount)
        {
            throw new ArgumentOutOfRangeException(
                "rows", row, $"The file has {rowCount} rows.");
        }
    }
}
