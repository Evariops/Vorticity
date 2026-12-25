using System;
using System.Buffers.Binary;

namespace Vorticity.Codecs;

/// <summary>
/// LZ4's block format over spans alone: every position is counted from the start of its span and checked against its length,
/// so that nothing depends on the width of an address. For the processes ManagedCompressions refuses
/// (<see cref="ManagedCodecs"/>), whose codec is several times as fast.
/// </summary>
/// <remarks>
/// A block is a run of sequences: a token, whose high four bits count the literals and whose low four the match's bytes past
/// four, each going on in bytes of 255 when it is fifteen; the literals; the match's distance back, two bytes, little-endian.
/// The last sequence is literals alone. A match starts at least twelve bytes before the content's end, and ends at least five.
/// </remarks>
internal static class SpanLz4
{
    private const int LeastMatch = 4;
    private const int LastMatchStart = 12;
    private const int LastLiterals = 5;
    private const int LongestDistance = 65_535;
    private const int CountMask = 15;
    private const int TableBits = 12;

    // How many positions in a row without a match before the search skips one more at each step.
    private const int SkipShift = 6;

    /// <summary>As <see cref="Lz4Blocks.Compress"/>: greedy, each position's four bytes sought where a hash of them was last met.</summary>
    internal static int Compress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        // Where each hash was last met, one past it; 0 for never.
        Span<int> table = stackalloc int[1 << TableBits];
        table.Clear();
        int written = 0;
        int anchor = 0;
        int at = 0;
        int tried = 1 << SkipShift;
        while (at <= source.Length - LastMatchStart)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(source[at..]);
            ref int met = ref table[(int)((word * 2_654_435_761u) >> (32 - TableBits))];
            int from = met - 1;
            met = at + 1;
            if (from < 0 || at - from > LongestDistance || BinaryPrimitives.ReadUInt32LittleEndian(source[from..]) != word)
            {
                at += tried++ >> SkipShift;
                continue;
            }

            tried = 1 << SkipShift;
            while (at > anchor && from > 0 && source[at - 1] == source[from - 1])
            {
                at--;
                from--;
            }

            int length = LeastMatch + source[(at + LeastMatch)..^LastLiterals].CommonPrefixLength(source[(from + LeastMatch)..]);
            written += Sequence(source[anchor..at], at - from, length, destination[written..]);
            at += length;
            anchor = at;
        }

        return written + Sequence(source[anchor..], distance: 0, length: LeastMatch, destination[written..]);
    }

    /// <summary>As <see cref="Lz4Blocks.TryDecompress"/>.</summary>
    internal static bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        int read = 0;
        int written = 0;
        while (read < source.Length)
        {
            int token = source[read++];
            int literals = token >> 4;
            if (!TryCount(source, ref read, ref literals, destination.Length - written) || literals > source.Length - read)
            {
                return false;
            }

            source.Slice(read, literals).CopyTo(destination[written..]);
            read += literals;
            written += literals;
            if (read == source.Length)
            {
                bytesWritten = written;
                return true;
            }

            if (source.Length - read < sizeof(ushort))
            {
                return false;
            }

            int distance = BinaryPrimitives.ReadUInt16LittleEndian(source[read..]);
            read += sizeof(ushort);
            int length = token & CountMask;
            if (distance == 0 || distance > written
                || !TryCount(source, ref read, ref length, destination.Length - written - LeastMatch))
            {
                return false;
            }

            length += LeastMatch;
            Repeat(destination, written, distance, length);
            written += length;
        }

        // No sequence of literals alone ended the block.
        return false;
    }

    // Copies the length bytes that start distance back from position at to it: a match longer than its distance repeats them.
    private static void Repeat(Span<byte> content, int at, int distance, int length)
    {
        Span<byte> into = content.Slice(at, length);
        int copied = Math.Min(distance, length);
        content.Slice(at - distance, copied).CopyTo(into);
        while (copied < length)
        {
            // What is copied so far is a whole number of the repeated bytes.
            int more = Math.Min(copied, length - copied);
            into[..more].CopyTo(into[copied..]);
            copied += more;
        }
    }

    // The rest of a count its token's four bits did not hold; false when the block ends within it, or when it passes most.
    private static bool TryCount(ReadOnlySpan<byte> source, ref int read, ref int count, int most)
    {
        if (count == CountMask)
        {
            byte more;
            do
            {
                if (read == source.Length || count > most)
                {
                    return false;
                }

                more = source[read++];
                count += more;
            }
            while (more == byte.MaxValue);
        }

        return count <= most;
    }

    // Writes a sequence of literals and of a match, or of literals alone for a distance of 0; its length.
    private static int Sequence(ReadOnlySpan<byte> literals, int distance, int length, Span<byte> destination)
    {
        int match = length - LeastMatch;
        int written = 1;
        destination[0] = (byte)((Math.Min(literals.Length, CountMask) << 4) | Math.Min(match, CountMask));
        written += Count(literals.Length, destination[written..]);
        literals.CopyTo(destination[written..]);
        written += literals.Length;
        if (distance != 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(destination[written..], (ushort)distance);
            written += sizeof(ushort);
            written += Count(match, destination[written..]);
        }

        return written;
    }

    // Writes the bytes of a count its token's four bits do not hold; how many.
    private static int Count(int count, Span<byte> destination)
    {
        if (count < CountMask)
        {
            return 0;
        }

        int written = 0;
        for (count -= CountMask; count >= byte.MaxValue; count -= byte.MaxValue)
        {
            destination[written++] = byte.MaxValue;
        }

        destination[written++] = (byte)count;
        return written;
    }
}
