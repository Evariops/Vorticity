using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Vorticity.Serialization;

namespace Vorticity.Indexes;

/// <summary>
/// The paths of a list column in an object, by emitter (<see cref="IndexKinds.PathCounts"/>): for each value of the columns
/// that name an emitter, the tree of the prefixes of its rows' lists, each node with the rows that end at it and those of its
/// descendants left out, its "others", and the exact sums of each measure over both. A node's total is not kept: it is its
/// own rows, its others and its kept children's totals, which a reader adds up in one walk from the leaves.
/// </summary>
/// <remarks>
/// <para>
/// The writer keeps each emitter's tree whole, complete, which answers a question exactly; an emitter whose tree passed its
/// most nodes is named with no tree, incomplete, and read as rows. The format keeps, for a writer that would leave the light
/// nodes of a tree out, each node's others and the share it kept by, which a bounded answer reads; this one writes a share
/// of 0 and no others. An emitter the region does not name has no row in the object.
/// </para>
/// <para>
/// The region is a header (the version, the columns of the emitter, of the lists and of the measures, the end the paths
/// start from, the share), the table of the distinct elements of every node, then the emitters by their bytes, each its key,
/// whether it is complete, its nodes and the bytes of its block, then the blocks. A node is its parent's rank in the block
/// plus one, 0 for the emitter's own node; its element's number plus one, 0 for the emitter's; its rows that end at it and
/// each sum over them; its others' rows and sums. Rows are varints, sums zigzag varints of 128 bits. The region's checksum is
/// the index directory's.
/// </para>
/// <para>
/// A checksum proves the bytes are those a writer wrote, not that the writer was this library: every count is held to the
/// bytes left, each thing it counts taking one byte at least, and a block to the bytes its nodes take at least, before
/// anything is allocated by it, and whatever does not read throws <see cref="VortexFormatException"/>.
/// </para>
/// </remarks>
internal sealed class PathCounts
{
    internal const byte Version = 1;

    private readonly byte[] _bytes;
    private readonly int[] _elementStarts;
    private readonly int[] _elementLengths;
    private readonly int[] _keyStarts;
    private readonly int[] _keyLengths;
    private readonly bool[] _complete;
    private readonly int[] _nodeCounts;
    private readonly int[] _blockStarts;
    private readonly int[] _blockLengths;

    private PathCounts(
        byte[] bytes, int[] byFields, int[] listFields, int[] measureFields, ListEnd end, double share, int[] elementStarts, int[] elementLengths,
        int[] keyStarts, int[] keyLengths, bool[] complete, int[] nodeCounts, int[] blockStarts, int[] blockLengths)
    {
        _bytes = bytes;
        ByFields = byFields;
        ListFields = listFields;
        MeasureFields = measureFields;
        End = end;
        Share = share;
        _elementStarts = elementStarts;
        _elementLengths = elementLengths;
        _keyStarts = keyStarts;
        _keyLengths = keyLengths;
        _complete = complete;
        _nodeCounts = nodeCounts;
        _blockStarts = blockStarts;
        _blockLengths = blockLengths;
    }

    /// <summary>The top-level columns whose values name an emitter, in their order.</summary>
    internal int[] ByFields { get; }

    /// <summary>The top-level list columns walked together.</summary>
    internal int[] ListFields { get; }

    /// <summary>The top-level integer columns each node sums.</summary>
    internal int[] MeasureFields { get; }

    /// <summary>The end of the lists the paths start from.</summary>
    internal ListEnd End { get; }

    /// <summary>The share of an emitter's weight a node kept weighs at least.</summary>
    internal double Share { get; }

    /// <summary>The emitters the region names.</summary>
    internal int Emitters => _keyStarts.Length;

    /// <summary>The bytes of the region, for a memo's count.</summary>
    internal int Bytes => _bytes.Length;

    /// <summary>Emitter <paramref name="emitter"/>'s key: each column's validity, length and bytes, as a prefix group composes an element.</summary>
    internal ReadOnlySpan<byte> KeyOf(int emitter) => _bytes.AsSpan(_keyStarts[emitter], _keyLengths[emitter]);

    /// <summary>Whether emitter <paramref name="emitter"/>'s tree left out no node and no row.</summary>
    internal bool IsComplete(int emitter) => _complete[emitter];

    /// <summary>The emitter whose key is <paramref name="key"/>, by a search of their sorted keys; -1 for one with no row in the object.</summary>
    internal int Find(ReadOnlySpan<byte> key)
    {
        int low = 0;
        int high = _keyStarts.Length - 1;
        while (low <= high)
        {
            int middle = (low + high) >>> 1;
            int order = KeyOf(middle).SequenceCompareTo(key);
            if (order == 0)
            {
                return middle;
            }

            if (order < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return -1;
    }

    /// <summary>The distinct elements of the region's trees.</summary>
    internal int Elements => _elementStarts.Length;

    /// <summary>Element <paramref name="element"/>'s bytes: for each list, its validity, its length and its bytes.</summary>
    internal ReadOnlySpan<byte> Element(int element) => _bytes.AsSpan(_elementStarts[element], _elementLengths[element]);

    /// <summary>Emitter <paramref name="emitter"/>'s tree, read out of its block, whose length <see cref="From"/> held its nodes to.</summary>
    internal PathTree TreeOf(int emitter)
    {
        int nodes = _nodeCounts[emitter];
        int measures = MeasureFields.Length;
        PathTree tree = new PathTree(nodes, measures);
        ReadOnlySpan<byte> block = _bytes.AsSpan(_blockStarts[emitter], _blockLengths[emitter]);
        int at = 0;
        for (int node = 0; node < nodes; node++)
        {
            int parent = Count(block, ref at) - 1;
            int element = Count(block, ref at) - 1;
            if (parent >= node || (node > 0 && parent < 0) || element >= _elementStarts.Length || (node > 0 && element < 0))
            {
                throw new VortexFormatException($"A path's node {node} names parent {parent} and element {element} in a tree of {nodes} nodes.");
            }

            tree.Parent[node] = parent;
            tree.Element[node] = element;
            tree.EndingRows[node] = Rows(block, ref at);
            for (int m = 0; m < measures; m++)
            {
                tree.EndingSums[(node * measures) + m] = ReadSum(block, ref at);
            }

            tree.OtherRows[node] = Rows(block, ref at);
            for (int m = 0; m < measures; m++)
            {
                tree.OtherSums[(node * measures) + m] = ReadSum(block, ref at);
            }
        }

        if (at != block.Length)
        {
            throw new VortexFormatException($"An emitter's paths hold {block.Length - at} bytes past their {nodes} nodes.");
        }

        return tree;
    }

    /// <summary>The region <paramref name="bytes"/> hold: its header, its elements and its emitters, the blocks read as asked.</summary>
    /// <exception cref="VortexFormatException">The bytes are not a region of paths this library reads.</exception>
    internal static PathCounts From(ReadOnlySpan<byte> bytes)
    {
        int at = 0;
        if (bytes.Length == 0 || bytes[at++] != Version)
        {
            throw new VortexFormatException($"A list's paths are of version {(bytes.Length == 0 ? 0 : bytes[0])}, which this library does not read.");
        }

        int[] by = Fields(bytes, ref at);
        int[] lists = Fields(bytes, ref at);
        int[] measures = Fields(bytes, ref at);
        ListEnd end = Byte(bytes, ref at) switch
        {
            0 => ListEnd.First,
            1 => ListEnd.Last,
            byte other => throw new VortexFormatException($"A list's paths start from end {other}."),
        };

        double share = BinaryPrimitives.ReadDoubleLittleEndian(Take(bytes, ref at, sizeof(double)));

        // An element is its length and its bytes, one byte at least.
        int elements = Count(bytes, ref at, least: 1);
        int[] elementStarts = new int[elements];
        int[] elementLengths = new int[elements];
        for (int e = 0; e < elements; e++)
        {
            elementLengths[e] = Count(bytes, ref at, least: 1);
            elementStarts[e] = at;
            at += elementLengths[e];
        }

        // An emitter is its key's length, whether it is complete, its nodes and its block's length, four bytes at least; a
        // node is its parent, its element, two counts of rows and two sums a measure, a byte each at least.
        int emitters = Count(bytes, ref at, least: 4);
        int[] keyStarts = new int[emitters];
        int[] keyLengths = new int[emitters];
        bool[] complete = new bool[emitters];
        int[] nodeCounts = new int[emitters];
        int[] blockLengths = new int[emitters];
        long nodeBytes = 4 + (2L * measures.Length);
        long blocks = 0;
        for (int e = 0; e < emitters; e++)
        {
            keyLengths[e] = Count(bytes, ref at, least: 1);
            keyStarts[e] = at;
            at += keyLengths[e];

            // Found by a search of the keys in their order: one out of it would hide an emitter, its rows answered as none.
            if (e > 0 && bytes.Slice(keyStarts[e - 1], keyLengths[e - 1]).SequenceCompareTo(bytes.Slice(keyStarts[e], keyLengths[e])) >= 0)
            {
                throw new VortexFormatException($"A list's paths hold emitter {e}'s key after one that does not sort before it.");
            }

            complete[e] = Byte(bytes, ref at) != 0;
            nodeCounts[e] = Count(bytes, ref at);
            blockLengths[e] = Count(bytes, ref at, least: 1);
            blocks += blockLengths[e];
            if (nodeCounts[e] * nodeBytes > blockLengths[e])
            {
                throw new VortexFormatException($"A list's paths name {nodeCounts[e]} nodes of {measures.Length} measures in a block of {blockLengths[e]} bytes.");
            }
        }

        if (blocks != bytes.Length - at)
        {
            throw new VortexFormatException($"A list's paths hold blocks of {blocks} bytes in the {bytes.Length - at} bytes past their emitters.");
        }

        int[] blockStarts = new int[emitters];
        for (int e = 0; e < emitters; e++)
        {
            blockStarts[e] = at;
            at += blockLengths[e];
        }

        return new PathCounts(
            bytes.ToArray(), by, lists, measures, end, share, elementStarts, elementLengths, keyStarts, keyLengths, complete, nodeCounts, blockStarts, blockLengths);
    }

    private static int[] Fields(ReadOnlySpan<byte> bytes, ref int at)
    {
        int count = Count(bytes, ref at, least: 1);
        int[] fields = new int[count];
        for (int i = 0; i < count; i++)
        {
            fields[i] = Count(bytes, ref at);
        }

        return fields;
    }

    /// <summary>A count of things that take <paramref name="least"/> bytes each, or a length of that many bytes: held to the bytes left.</summary>
    private static int Count(ReadOnlySpan<byte> bytes, ref int at, int least)
    {
        int count = Count(bytes, ref at);
        return count <= (bytes.Length - at) / least
            ? count
            : throw new VortexFormatException($"A list's paths count {count} things of {least} bytes at least at {at}, where {bytes.Length - at} bytes are left.");
    }

    private static int Count(ReadOnlySpan<byte> bytes, ref int at)
    {
        ulong value = Varint.Read64<Errors>(bytes, ref at);
        return value <= int.MaxValue ? (int)value : throw new VortexFormatException($"A list's paths count {value} at {at}.");
    }

    private static long Rows(ReadOnlySpan<byte> bytes, ref int at)
    {
        ulong value = Varint.Read64<Errors>(bytes, ref at);
        return value <= long.MaxValue ? (long)value : throw new VortexFormatException($"A list's paths count {value} rows at {at}.");
    }

    private static byte Byte(ReadOnlySpan<byte> bytes, ref int at) =>
        at < bytes.Length ? bytes[at++] : throw new VortexFormatException($"A list's paths end at {at}, where a byte was due.");

    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> bytes, ref int at, int length)
    {
        if (length > bytes.Length - at)
        {
            throw new VortexFormatException($"A list's paths end at {bytes.Length}, where {length} bytes were due at {at}.");
        }

        ReadOnlySpan<byte> taken = bytes.Slice(at, length);
        at += length;
        return taken;
    }

    /// <summary>A sum: a zigzag varint of 128 bits.</summary>
    private static Int128 ReadSum(ReadOnlySpan<byte> bytes, ref int at)
    {
        // A sum of few bytes, as most are, is read in 64 bits.
        ulong low = 0;
        for (int i = 0; i < 9 && at + i < bytes.Length; i++)
        {
            byte b = bytes[at + i];
            low |= (ulong)(b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0)
            {
                at += i + 1;
                return (long)(low >> 1) ^ -(long)(low & 1);
            }
        }

        UInt128 value = 0;
        int shift = 0;
        while (true)
        {
            if (at >= bytes.Length)
            {
                throw new VortexFormatException($"A list's paths end inside a sum at {at}.");
            }

            byte b = bytes[at++];
            if (shift == 126 && (b & 0x7C) != 0)
            {
                throw new VortexFormatException($"A list's paths hold a sum past 128 bits at {at}.");
            }

            value |= (UInt128)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                break;
            }

            shift += 7;
            if (shift >= 128)
            {
                throw new VortexFormatException($"A list's paths hold a sum too wide at {at}.");
            }
        }

        return (Int128)(value >> 1) ^ -(Int128)(value & 1);
    }

    /// <summary>The bytes a sum takes at most: seven bits a byte.</summary>
    internal const int MaxSumLength = 19;

    /// <summary>Writes <paramref name="value"/> as a zigzag varint of 128 bits at the head of <paramref name="into"/>: the bytes it takes.</summary>
    internal static int WriteSum(Span<byte> into, Int128 value)
    {
        UInt128 zigzag = (UInt128)((value << 1) ^ (value >> 127));
        int at = 0;
        while (zigzag > ulong.MaxValue)
        {
            into[at++] = (byte)((byte)zigzag | 0x80);
            zigzag >>= 7;
        }

        return at + Varint.Write(into[at..], (ulong)zigzag);
    }

    /// <summary>Writes <paramref name="value"/> as a varint.</summary>
    internal static void WriteCount(List<byte> into, ulong value)
    {
        Span<byte> bytes = stackalloc byte[Varint.MaxLength64];
        int length = Varint.Write(bytes, value);
        for (int i = 0; i < length; i++)
        {
            into.Add(bytes[i]);
        }
    }

    private readonly struct Errors : IVarintErrors
    {
        public static ulong Truncated(int position) => throw new VortexFormatException($"A list's paths end inside a varint at {position}.");

        public static ulong Malformed(int position, byte value) => throw new VortexFormatException($"A list's paths hold a varint too wide at {position}.");
    }
}

/// <summary>
/// The tree of one emitter's paths in an object, as <see cref="PathCounts.TreeOf"/> reads it: node 0 the emitter's own, the
/// empty prefix, then each kept node after its parent, with the rows that end at it and those of its descendants left out.
/// </summary>
internal sealed class PathTree
{
    internal PathTree(int nodes, int measures)
    {
        Measures = measures;
        Parent = new int[nodes];
        Element = new int[nodes];
        EndingRows = new long[nodes];
        EndingSums = new Int128[nodes * measures];
        OtherRows = new long[nodes];
        OtherSums = new Int128[nodes * measures];
    }

    internal int Count => Parent.Length;

    internal int Measures { get; }

    /// <summary>Each node's parent, -1 for the emitter's.</summary>
    internal int[] Parent { get; }

    /// <summary>Each node's element, a number of the region's table, -1 for the emitter's.</summary>
    internal int[] Element { get; }

    internal long[] EndingRows { get; }

    internal Int128[] EndingSums { get; }

    internal long[] OtherRows { get; }

    internal Int128[] OtherSums { get; }
}
