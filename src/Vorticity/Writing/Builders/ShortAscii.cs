using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Vorticity.Writing;

/// <summary>Short texts of ASCII characters, turned into UTF-8 without a call: most of what a column of names, codes or paths holds.</summary>
internal static class ShortAscii
{
    /// <summary>The lengths of the texts taken here, in characters.</summary>
    internal const int Least = 8;
    internal const int Most = 32;

    private const ushort PastAscii = 0xFF80;

    /// <summary>
    /// Writes the <paramref name="length"/> characters at <paramref name="text"/> to <paramref name="into"/>, a byte each,
    /// when all are ASCII; writes nothing of use otherwise. The length is <see cref="Least"/> to <see cref="Most"/>.
    /// </summary>
    /// <remarks>The first and the last characters are read as two whole vectors, which overlap when the length is no multiple of one.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryWrite(ref char text, int length, ref byte into)
    {
        ref ushort from = ref Unsafe.As<char, ushort>(ref text);
        nuint last = (nuint)(length - Vector128<ushort>.Count);
        Vector128<ushort> head = Vector128.LoadUnsafe(ref from);
        Vector128<ushort> tail = Vector128.LoadUnsafe(ref from, last);
        if (length <= Vector128<byte>.Count)
        {
            if (((head | tail) & Vector128.Create(PastAscii)) != Vector128<ushort>.Zero)
            {
                return false;
            }

            Vector128<byte> both = Vector128.Narrow(head, tail);
            Unsafe.WriteUnaligned(ref into, both.AsUInt64().ToScalar());
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref into, last), both.AsUInt64().GetElement(1));
            return true;
        }

        nuint half = (nuint)Vector128<ushort>.Count;
        Vector128<ushort> second = Vector128.LoadUnsafe(ref from, half);
        Vector128<ushort> before = Vector128.LoadUnsafe(ref from, last - half);
        if (((head | second | before | tail) & Vector128.Create(PastAscii)) != Vector128<ushort>.Zero)
        {
            return false;
        }

        Vector128.Narrow(head, second).StoreUnsafe(ref into);
        Vector128.Narrow(before, tail).StoreUnsafe(ref into, last - half);
        return true;
    }
}
