using System;
using Vorticity.Types;

namespace Vorticity.Arrays.Decoders.Canonical;

/// <summary>
/// The offsets a take of a few rows needs of a child holding one offset a row and one past the last: each wanted row's and
/// the next, rather than the child whole.
/// </summary>
internal static class OffsetPairs
{
    /// <summary>
    /// Rows of an array whose offsets are read whole whatever a take wants of it: so few decode as fast as the few a take
    /// names, whose selection is a buffer of its own where offsets stored as they are need none.
    /// </summary>
    internal const int WholeRows = 2 * 1_024;

    /// <summary>
    /// Decodes the offsets of the rows of <paramref name="wanted"/>, ascending, from child <paramref name="child"/>, and
    /// writes into <paramref name="starts"/> where each row's lies among those decoded, the one after it being its end; the
    /// child's first offset lies before them all when <paramref name="first"/> says so.
    /// </summary>
    /// <param name="context">The decode.</param>
    /// <param name="node">The array.</param>
    /// <param name="child">The offsets' position among its children.</param>
    /// <param name="type">The offsets' type, a non-nullable integer.</param>
    /// <param name="offsetCount">The offsets the child holds: the rows and one.</param>
    /// <param name="wanted">The rows.</param>
    /// <param name="starts">As many entries as rows.</param>
    /// <param name="first">Whether the child's first offset is read too, for a caller that checks it.</param>
    /// <param name="name">The child, as a message names it.</param>
    /// <returns>The offsets decoded, checked to be of the type and as many as asked.</returns>
    internal static CanonicalNode Decode(
        ArrayDecodeContext context, scoped in ArrayNode node, int child, DType type, int offsetCount,
        scoped ReadOnlySpan<int> wanted, scoped Span<int> starts, bool first, string name)
    {
        // Wanted rows ascend, so each row's first offset is the one the row before it ended at or a new one, and its second
        // always follows its first: row k spans the offsets decoded at starts[k] and the one after.
        Span<int> stack = stackalloc int[129];
        using Scratch<int> needed = new Scratch<int>((2 * wanted.Length) + 1, stack);
        Span<int> rows = needed.Span;
        int used = 0;
        if (first)
        {
            rows[used++] = 0;
        }

        for (int k = 0; k < wanted.Length; k++)
        {
            int row = wanted[k];
            if (used == 0 || row != rows[used - 1])
            {
                rows[used++] = row;
            }

            starts[k] = used - 1;
            rows[used++] = row + 1;
        }

        int index = context.DecodeChildSelected(in node, child, type, offsetCount, rows[..used]);
        return CanonicalSupport.RequirePrimitiveChild(context, index, type.PType, used, name);
    }
}
