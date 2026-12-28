using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;

namespace Vorticity.Compute;

internal static partial class ComparisonKernels
{
    /// <summary>
    /// The bytes of values searched at once: few in the first run and in one that follows a run that did not pay, twice as
    /// many after each that did, up to what the second cache holds beside the views.
    /// </summary>
    private const int LeastRunBytes = 2 * 1024;
    private const int MostRunBytes = 64 * 1024;

    /// <summary>The bytes two values may lie apart and still be searched together: less than a search costs to start.</summary>
    private const int RunGap = 16;

    /// <summary>
    /// The rows of a run for each row that ends its search, the run's end included: with fewer, a search a run starts as many
    /// times as one a row does, and places what it finds besides.
    /// </summary>
    private const int RowsASearch = 8;

    /// <summary>The rows answered one by one after a run that did not pay, twice as many after each other one, and their most.</summary>
    private const int LeastAlone = 64;
    private const int MostAlone = 1024;

    /// <summary>The rows inline in their views a run answers on its way at most, each a search of its own.</summary>
    private const int MostInline = 32;

    /// <summary>A predicate that holds of no value its pattern does not occur in.</summary>
    private interface IRunMatch : IBytesMatch
    {
        /// <summary>Whether it holds of <paramref name="value"/>, which <paramref name="pattern"/> occurs in.</summary>
        static abstract bool HoldsWith(ReadOnlySpan<byte> value, ReadOnlySpan<byte> pattern);
    }

    /// <summary>
    /// A predicate that holds only where <paramref name="needle"/> occurs, over the values that lie one after another in
    /// their buffer as over one text: a search a run of rows, where one a row spends most of its time starting.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An occurrence is placed on the row whose value it starts in, and the search goes on after that value. One that ends
    /// past its value, or starts between two, is none; no later one of the same value could end within it either. Rows
    /// whose bytes are inline in their view, and nulls, are answered on the way and break no run: they hold no byte of the
    /// buffer.
    /// </para>
    /// <para>
    /// A run pays while it holds many rows and few that match. After one that did not, over values picked out of a larger
    /// column, short ones, or a needle most rows hold, the rows that follow are answered one by one before another is tried.
    /// </para>
    /// </remarks>
    private static void MatchRuns<TMatch>(
        CanonicalNode node, ValidityMask mask, ReadOnlySpan<byte> needle, byte escape, Span<byte> destination)
        where TMatch : struct, IRunMatch
    {
        if (needle.IsEmpty)
        {
            MatchRows<TMatch>(node, mask, 0, needle, escape, destination);
            return;
        }

        ReadOnlySpan<ulong> views = MemoryMarshal.Cast<byte, ulong>(node.Views.Span);
        int bytes = LeastRunBytes;
        int alone = LeastAlone;
        int row = 0;
        while (row < destination.Length)
        {
            int next = MatchRun<TMatch>(node, views, mask, row, bytes, needle, escape, destination, out int searches);
            bool paid = next - row >= (long)searches * RowsASearch;
            row = next;
            if (paid)
            {
                bytes = Math.Min(bytes * 2, MostRunBytes);
                alone = LeastAlone;
                continue;
            }

            int through = Math.Min(destination.Length, row + alone);
            MatchRows<TMatch>(node, mask, row, needle, escape, destination[..through]);
            row = through;
            bytes = LeastRunBytes;
            alone = Math.Min(alone * 2, MostAlone);
        }
    }

    /// <summary>
    /// Answers the rows from <paramref name="row"/> on whose values lie one after another, up to the one that reaches
    /// <paramref name="bytes"/>, and returns the first it did not; <paramref name="searches"/> is how many searches it took.
    /// </summary>
    private static int MatchRun<TMatch>(
        CanonicalNode node, ReadOnlySpan<ulong> views, ValidityMask mask, int row, int bytes, ReadOnlySpan<byte> needle,
        byte escape, Span<byte> destination, out int searches)
        where TMatch : struct, IRunMatch
    {
        ViewValues values = new ViewValues(node);
        bool allValid = mask.AllValid;
        int first = -1;
        int last = -1;
        uint buffer = 0;
        uint start = 0;
        long end = 0;
        searches = 1;
        for (; row < destination.Length && end - start < bytes && searches <= MostInline; row++)
        {
            if (!allValid && !mask.IsValid(row))
            {
                destination[row] = Trilean.Unknown;
                continue;
            }

            if (!Placed(views, row, out uint held, out uint at, out uint size))
            {
                destination[row] = TMatch.Holds(values.At(row), needle, escape) ? Trilean.True : Trilean.False;
                searches++;
                continue;
            }

            if (first < 0)
            {
                (first, buffer, start) = (row, held, at);
            }
            else if (held != buffer || at < end || at > end + RunGap)
            {
                break;
            }

            destination[row] = Trilean.False;
            last = row;
            end = at + (long)size;
        }

        if (first >= 0)
        {
            searches += Place<TMatch>(views, mask, first, values.Through(last, buffer, start, end), start, needle, destination);
        }

        return row;
    }

    /// <summary>
    /// Searches <paramref name="run"/>, the values from row <paramref name="row"/> on, which starts at
    /// <paramref name="start"/> of its buffer, answers true for the rows that hold the needle, and returns how many times it
    /// found it.
    /// </summary>
    private static int Place<TMatch>(
        ReadOnlySpan<ulong> views, ValidityMask mask, int row, ReadOnlySpan<byte> run, uint start, ReadOnlySpan<byte> needle,
        Span<byte> destination)
        where TMatch : struct, IRunMatch
    {
        _ = Placed(views, row, out _, out _, out uint size);
        int finds = 0;
        int from = 0;
        int valueStart = 0;
        int valueEnd = (int)size;
        while (from < run.Length)
        {
            int found = run[from..].IndexOf(needle);
            if (found < 0)
            {
                break;
            }

            // The run ends with a value, so that some value ends past any place of it.
            finds++;
            int at = from + found;
            while (at >= valueEnd)
            {
                row++;
                if ((mask.AllValid || mask.IsValid(row)) && Placed(views, row, out _, out uint offset, out size))
                {
                    valueStart = (int)(offset - start);
                    valueEnd = valueStart + (int)size;
                }
            }

            if (at < valueStart)
            {
                from = valueStart;
                continue;
            }

            if (at + needle.Length <= valueEnd && TMatch.HoldsWith(run[valueStart..valueEnd], needle))
            {
                destination[row] = Trilean.True;
            }

            from = valueEnd;
        }

        return finds;
    }

    /// <summary>
    /// Where the bytes of row <paramref name="row"/> lie in the data buffers, as its view, two little-endian words, tells it;
    /// false when they are inline in the view.
    /// </summary>
    private static bool Placed(ReadOnlySpan<ulong> views, int row, out uint buffer, out uint offset, out uint size)
    {
        ReadOnlySpan<ulong> view = views.Slice(row * 2, 2);
        ulong place = BitConverter.IsLittleEndian ? view[1] : BinaryPrimitives.ReverseEndianness(view[1]);
        size = (uint)(BitConverter.IsLittleEndian ? view[0] : BinaryPrimitives.ReverseEndianness(view[0]));
        buffer = (uint)place;
        offset = (uint)(place >> 32);
        return size > ViewValues.InlineBytes;
    }
}
