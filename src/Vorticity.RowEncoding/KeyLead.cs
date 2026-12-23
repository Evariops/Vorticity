using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Vorticity.RowEncoding;

/// <summary>
/// The first sixteen bytes of a row's key, as two big-endian numbers, zeros past its end: of two keys, the one whose lead is
/// the smaller comes first, as their bytes order them, and leads that are the same say nothing, the keys to be compared whole.
/// </summary>
/// <remarks>
/// What a merge keeps of each input's current key: reading a key back from its batch, then comparing two by their bytes, took
/// four fifths of a merge of 160 inputs. Sixteen bytes and not eight: a key opens with the byte that sorts its nulls, so that
/// the last byte of an integer of eight, all that tells a sequence's rows apart, is the ninth.
/// </remarks>
internal readonly record struct KeyLead(ulong First, ulong Next)
{
    private const int Size = 2 * sizeof(ulong);

    /// <summary>The lead of <paramref name="key"/>.</summary>
    internal static KeyLead Of(ReadOnlySpan<byte> key)
    {
        if (key.Length < Size)
        {
            Span<byte> padded = stackalloc byte[Size];
            padded.Clear();
            key.CopyTo(padded);
            return Read(ref padded[0]);
        }

        return Read(ref Unsafe.AsRef(in key[0]));
    }

    /// <summary>The lead of the key of <paramref name="size"/> bytes at <paramref name="at"/>, whose bytes and those after them are <paramref name="bytes"/>.</summary>
    internal static KeyLead Of(ReadOnlySpan<byte> bytes, int at, int size)
    {
        // Most keys are shorter than a lead: read past their end, among the keys after them, and those bytes cleared.
        if ((uint)at > (uint)bytes.Length || bytes.Length - at < Size)
        {
            return Of(bytes.Slice(at, size));
        }

        KeyLead read = Read(ref Unsafe.AsRef(in bytes[at]));
        return size switch
        {
            >= Size => read,
            > sizeof(ulong) => read with { Next = read.Next & (ulong.MaxValue << (8 * (Size - size))) },
            sizeof(ulong) => read with { Next = 0 },
            > 0 => new KeyLead(read.First & (ulong.MaxValue << (8 * (sizeof(ulong) - size))), 0),
            _ => default,
        };
    }

    private static KeyLead Read(ref byte at)
    {
        ulong first = Unsafe.ReadUnaligned<ulong>(ref at);
        ulong next = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref at, sizeof(ulong)));
        return BitConverter.IsLittleEndian
            ? new KeyLead(BinaryPrimitives.ReverseEndianness(first), BinaryPrimitives.ReverseEndianness(next))
            : new KeyLead(first, next);
    }

    /// <summary>The order of two keys by their leads: 0 when they do not tell.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Compare(in KeyLead left, in KeyLead right) =>
        left.First != right.First ? (left.First < right.First ? -1 : 1)
        : left.Next != right.Next ? (left.Next < right.Next ? -1 : 1)
        : 0;
}
