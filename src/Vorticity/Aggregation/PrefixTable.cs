using System;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;

namespace Vorticity.Aggregating;

/// <summary>
/// The prefixes of the rows' lists, a node each: the root, the empty prefix, then each list's elements one by one from its
/// root end, each element the child of the prefix before it. A node holds the rows through it and those whose list ends at
/// it, and the exact sum of each measure over both. A row's lists, several parallel ones for a key of several, are walked
/// together, an element of the path the tuple of their elements of one rank.
/// </summary>
/// <remarks>
/// <para>
/// Each distinct element is numbered once, in a table of its bytes: for each list of the key, a flag of its validity, its
/// length in four bytes and its bytes, the elements end to end in one block. A function called from a thousand others is held
/// and compared once, not once a node.
/// </para>
/// <para>
/// A node is found by its parent and its element's number: an open-addressing table over the hash of the parent's hash and the
/// element's, a hash that depends on the path alone, so that two tables of the same paths hash their nodes alike and a
/// merge finds a node with no rehash of its path, and an order breaks its ties by it alike in every run.
/// </para>
/// <para>
/// A node is placed by the low bits of its hash. Paths can be built to share them, and so one run of the probe sequence: a
/// node that would land <see cref="MaxProbes"/> slots past its own spreads the table, which places every node again by the
/// high bits of its hash times an odd number drawn once a process, which such paths cannot have been built against. The
/// hashes stay as they are. Until then every node sits closer than that to its own slot, so no lookup probes further: a
/// growth places the nodes again in the order they came, and none lands further than it was. The elements are placed so from
/// the first.
/// </para>
/// <para>
/// Nodes are numbered by 32-bit integers, and the slots, twice the nodes, double: a table holds 2^29 nodes at most, and
/// 2 GB of the bytes of its elements. Past either, it throws a <see cref="VortexUnsupportedException"/> that says so.
/// </para>
/// <para>
/// A node is a record of half a cache line, and a slot holds its number under as many bits of its hash as the number leaves,
/// so that a probe reads a slot and the record of the node it looks for, and no other's. Each waits for the one before, at
/// every element of every row; a caller that knows the hashes of the paths to come, which no node need be found for, asks for
/// all of them first (<see cref="Fetch"/>), and for those of the elements it numbers (<see cref="FetchElements"/>).
/// </para>
/// <para>
/// Every array is a block of the pool under the question's memory, grown by doubling, given back by <see cref="Release"/>. A
/// question's table is refused none: before the rows that may grow it, its caller asks for what they take
/// (<see cref="GrowthFor"/>), and writes the table to the scratch when there is no room (<see cref="PrefixRuns"/>).
/// </para>
/// </remarks>
internal sealed class PrefixTable
{
    internal const int FirstNodes = 1 << 10;
    private const int FirstElements = 1 << 8;

    /// <summary>The nodes a table holds at most: twice as many slots, a power of two, are what an array of the pool holds.</summary>
    internal const int MostNodes = 1 << 29;

    /// <summary>How far past its own slot a node lands before the table spreads: linear probing at half load keeps its runs far shorter.</summary>
    private const int MaxProbes = 128;

    /// <summary>The odd number a path's hash is multiplied by to place its node once a table spreads, and an element's always, drawn once a process.</summary>
    private static readonly ulong Odd = ((ulong)Random.Shared.NextInt64() << 1) | 1;

    private readonly QueryMemory? _memory;
    private readonly MemoryAccount? _account;
    private readonly int _measures;
    private readonly int _mostNodes;
    private int _count;

    // The nodes the blocks hold room for, set once a growth has grown every one of them.
    private int _room;
    private Block<Node> _nodes;
    private Block<Int128> _sums;
    private Block<Int128> _endingSums;

    // 0 for none, or a node's number plus one, in the low bits a slot's index takes, under the same bits of its hash's high half.
    private Block<uint> _slots;

    // 0 until the table spreads, then Odd; and what a product is shifted by to keep the slots' bits.
    private ulong _spread;
    private int _shift;

    // The elements: a record each, their bytes end to end, and the slots they are found by, laid as the nodes' are.
    private int _elementCount;
    private int _elementRoom;
    private Block<ElementRecord> _elements;
    private Block<uint> _elementSlots;
    private Block<byte> _bytes;
    private int _used;

    /// <summary>An empty table of <paramref name="measures"/> measures, the root alone, its blocks under <paramref name="memory"/>.</summary>
    internal PrefixTable(int measures, QueryMemory? memory)
        : this(measures, memory, null)
    {
    }

    /// <summary>
    /// An empty table of <paramref name="measures"/> measures, its blocks counted in <paramref name="account"/>, a writer's,
    /// that refuses to grow past <paramref name="mostNodes"/> nodes as it does past <see cref="MostNodes"/>: what a test of
    /// that refusal sets lower.
    /// </summary>
    internal PrefixTable(int measures, MemoryAccount account, int mostNodes = MostNodes)
        : this(measures, null, account)
    {
        _mostNodes = mostNodes;
    }

    private PrefixTable(int measures, QueryMemory? memory, MemoryAccount? account)
    {
        _memory = memory;
        _account = account;
        _measures = measures;
        _mostNodes = MostNodes;
        Start();
    }

    /// <summary>The first blocks, the root alone in them.</summary>
    private void Start()
    {
        int measures = _measures;
        try
        {
            _nodes = Rent<Node>(FirstNodes);
            _sums = Rent<Int128>(Math.Max(1, FirstNodes * measures));
            _endingSums = Rent<Int128>(Math.Max(1, FirstNodes * measures));
            _slots = Rent<uint>(2 * FirstNodes);
            _elements = Rent<ElementRecord>(FirstElements);
            _elementSlots = Rent<uint>(2 * FirstElements);
            _bytes = Rent<byte>(32 * FirstElements);
        }
        catch
        {
            // A table refused is no one's to release: the blocks it got go back with the refusal.
            Release();
            throw;
        }

        _room = FirstNodes;
        _elementRoom = FirstElements;
        Clear();
    }

    /// <summary>The table empty, the root alone, in the blocks it holds.</summary>
    internal void Clear()
    {
        _slots.AsSpan().Clear();
        _shift = 64 - BitOperations.Log2((uint)_slots.Length);
        _spread = 0;
        _count = 1;
        _elementSlots.AsSpan().Clear();
        _elementCount = 0;
        _used = 0;
        _nodes[0] = new Node { Parent = -1 };
        Sums(0).Clear();
        EndingSums(0).Clear();
    }

    /// <summary>The table empty, in its first blocks: those it grew into given back.</summary>
    internal void Restart()
    {
        Release();
        Start();
    }

    /// <summary>What a question's table draws its blocks on first, while it grows: what the step holds ahead for them.</summary>
    internal MemoryStep? Step { get; set; }

    /// <summary>The bytes of the blocks of an empty table of <paramref name="measures"/> measures.</summary>
    internal static long FirstBytes(int measures) =>
        NodeBytes(FirstNodes, measures) + ElementBytesOf(FirstElements) + Blocks.BytesFor<byte>(32 * FirstElements);

    private static long NodeBytes(int nodes, int measures) =>
        Blocks.BytesFor<Node>(nodes) + (2 * Blocks.BytesFor<Int128>(Math.Max(1, nodes * measures))) + Blocks.BytesFor<uint>(2 * nodes);

    private static long ElementBytesOf(int elements) => Blocks.BytesFor<ElementRecord>(elements) + Blocks.BytesFor<uint>(2 * elements);

    /// <summary>The bytes of the table's blocks.</summary>
    internal long Held => NodeBytes(_room, _measures) + ElementBytesOf(_elementRoom) + _bytes.Length;

    /// <summary>
    /// The bytes of the blocks the table rents to take <paramref name="nodes"/> nodes more, and <paramref name="elements"/>
    /// elements of <paramref name="bytes"/> bytes: every one along the way, those they replace given back since; 0 while its
    /// blocks have the room, <see cref="long.MaxValue"/> past what a table holds.
    /// </summary>
    internal long GrowthFor(int nodes, int elements, long bytes)
    {
        long growth = 0;
        for (int room = _room; _count + (long)nodes > room; growth += NodeBytes(room, _measures))
        {
            if (room >= _mostNodes || 2L * room * _measures > Array.MaxLength)
            {
                return long.MaxValue;
            }

            room *= 2;
        }

        for (int room = _elementRoom; _elementCount + (long)elements > room; growth += ElementBytesOf(room))
        {
            if (room >= MostNodes)
            {
                return long.MaxValue;
            }

            room *= 2;
        }

        if (_used + bytes > Array.MaxLength)
        {
            return long.MaxValue;
        }

        for (long length = _bytes.Length; _used + bytes > length; growth += length)
        {
            length = Math.Min(Array.MaxLength, 2 * length);
        }

        return growth;
    }

    /// <summary>Whether a node has the path hash <paramref name="hash"/>.</summary>
    internal bool HoldsPath(ulong hash)
    {
        ReadOnlySpan<uint> slots = _slots.AsSpan();
        int mask = slots.Length - 1;
        uint above = (uint)(hash >> 32) & ~(uint)mask;
        for (int slot = Home(hash, mask); slots[slot] is uint at and not 0; slot = (slot + 1) & mask)
        {
            if ((at & ~(uint)mask) == above && _nodes[(int)(at & (uint)mask) - 1].Hash == hash)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether an element has the hash <paramref name="hash"/>.</summary>
    internal bool HoldsElement(ulong hash)
    {
        ReadOnlySpan<uint> slots = _elementSlots.AsSpan();
        int mask = slots.Length - 1;
        uint above = (uint)hash & ~(uint)mask;
        for (int slot = ElementHome(hash, mask); slots[slot] is uint at and not 0; slot = (slot + 1) & mask)
        {
            if ((at & ~(uint)mask) == above && _elements[(int)(at & (uint)mask) - 1].Hash == hash)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The nodes, the root included.</summary>
    internal int Count => _count;

    /// <summary>The measures each node sums.</summary>
    internal int Measures => _measures;

    /// <summary>The distinct elements of the nodes, and those numbered for a node none was made for.</summary>
    internal int Elements => _elementCount;

    /// <summary>The hash of element <paramref name="number"/>.</summary>
    internal ulong ElementHash(int number) => _elements[number].Hash;

    /// <summary>The child of <paramref name="parent"/> of path hash <paramref name="hash"/> and element <paramref name="element"/>, -1 when there is none: none is made.</summary>
    internal int Find(int parent, ulong hash, int element) => Probe(parent, hash, element, out _);

    /// <summary>The child of <paramref name="parent"/> whose element is number <paramref name="element"/>, -1 when there is none: none is made.</summary>
    internal int Find(int parent, int element) =>
        element < 0 ? -1 : Probe(parent, HashOf(_nodes[parent].Hash, _elements[element].Hash), element, out _);

    /// <summary>The child of <paramref name="parent"/> whose element is of bytes <paramref name="element"/>, -1 when there is none.</summary>
    internal int Find(int parent, ReadOnlySpan<byte> element) => Find(parent, FindElement(HashOf(element), element, out _));

    /// <summary>The hash of an element of bytes <paramref name="element"/>.</summary>
    internal static ulong HashOf(ReadOnlySpan<byte> element) => XxHash3.HashToUInt64(element);

    /// <summary>
    /// The hash of the path one element, of hash <paramref name="element"/>, longer than one of hash <paramref name="parent"/>,
    /// the root's 0: known with no node found. No two elements of distinct hashes give one parent's children the same.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong HashOf(ulong parent, ulong element)
    {
        ulong hash = unchecked((parent * 0x9E3779B97F4A7C15) + element);
        hash = unchecked((hash ^ (hash >> 32)) * 0xD6E8FEB86659FD93);
        return hash ^ (hash >> 32);
    }

    /// <summary>The child of <paramref name="parent"/> of path hash <paramref name="hash"/> and element <paramref name="element"/>, -1 for none; the slot the probe ended at.</summary>
    private int Probe(int parent, ulong hash, int element, out int slot)
    {
        ReadOnlySpan<uint> slots = _slots.AsSpan();
        int mask = slots.Length - 1;
        uint above = (uint)(hash >> 32) & ~(uint)mask;
        slot = Home(hash, mask);
        while (true)
        {
            uint at = slots[slot];
            if (at == 0)
            {
                return -1;
            }

            if ((at & ~(uint)mask) == above)
            {
                int node = (int)(at & (uint)mask) - 1;
                ref readonly Node held = ref _nodes[node];
                if (held.Parent == parent && held.Element == element)
                {
                    return node;
                }
            }

            slot = (slot + 1) & mask;
        }
    }

    /// <summary>The number of the element of bytes <paramref name="element"/>, numbered as it first comes.</summary>
    internal int Number(ReadOnlySpan<byte> element) => Number(HashOf(element), element);

    /// <summary><see cref="Number(ReadOnlySpan{byte})"/>, the element's hash known.</summary>
    internal int Number(ulong hash, ReadOnlySpan<byte> element)
    {
        int number = FindElement(hash, element, out int slot);
        return number >= 0 ? number : AddElement(hash, element, slot);
    }

    /// <summary>The number of the element of hash <paramref name="hash"/> and bytes <paramref name="element"/>, -1 for none; the slot the probe ended at.</summary>
    private int FindElement(ulong hash, ReadOnlySpan<byte> element, out int slot)
    {
        ReadOnlySpan<uint> slots = _elementSlots.AsSpan();
        int mask = slots.Length - 1;
        uint above = (uint)hash & ~(uint)mask;
        slot = ElementHome(hash, mask);
        while (true)
        {
            uint at = slots[slot];
            if (at == 0)
            {
                return -1;
            }

            if ((at & ~(uint)mask) == above)
            {
                int number = (int)(at & (uint)mask) - 1;
                ref readonly ElementRecord held = ref _elements[number];
                if (held.Hash == hash && _bytes.AsSpan(held.Start, held.Length).SequenceEqual(element))
                {
                    return number;
                }
            }

            slot = (slot + 1) & mask;
        }
    }

    /// <summary>The slot an element of hash <paramref name="hash"/> starts its probe at: elements built to share it cannot know <see cref="Odd"/>.</summary>
    private static int ElementHome(ulong hash, int mask) => (int)(unchecked(hash * Odd) >> 32) & mask;

    /// <summary>
    /// Asks the caches for what the children of path hashes <paramref name="hashes"/> are found by, the slots of all of them,
    /// then their records: nothing for a table a private cache holds.
    /// </summary>
    internal unsafe void Fetch(ReadOnlySpan<ulong> hashes)
    {
        if (!Sse.IsSupported || _count < FetchedNodes)
        {
            return;
        }

        fixed (uint* slots = _slots.AsSpan())
        fixed (Node* nodes = _nodes.AsSpan())
        {
            int mask = _slots.Length - 1;
            foreach (ulong hash in hashes)
            {
                Sse.Prefetch0(slots + Home(hash, mask));
            }

            // The record a slot of the hash's own bits names alone: any other's is not read.
            foreach (ulong hash in hashes)
            {
                uint at = slots[Home(hash, mask)] ^ ((uint)(hash >> 32) & ~(uint)mask);
                if (at - 1 < (uint)mask)
                {
                    Sse.Prefetch0(nodes + at - 1);
                }
            }
        }
    }

    /// <summary>The nodes from which the table is past what a private cache holds.</summary>
    private const int FetchedNodes = 1 << 14;

    /// <summary>
    /// Asks the caches for what the elements of hashes <paramref name="hashes"/> are found by, the slots of all of them, then
    /// their records, then their bytes: nothing for a table a private cache holds.
    /// </summary>
    internal unsafe void FetchElements(ReadOnlySpan<ulong> hashes)
    {
        if (!Sse.IsSupported || _elementCount < FetchedNodes)
        {
            return;
        }

        fixed (uint* slots = _elementSlots.AsSpan())
        fixed (ElementRecord* elements = _elements.AsSpan())
        fixed (byte* bytes = _bytes.AsSpan())
        {
            int mask = _elementSlots.Length - 1;
            foreach (ulong hash in hashes)
            {
                Sse.Prefetch0(slots + ElementHome(hash, mask));
            }

            foreach (ulong hash in hashes)
            {
                uint at = slots[ElementHome(hash, mask)] ^ ((uint)hash & ~(uint)mask);
                if (at - 1 < (uint)mask)
                {
                    Sse.Prefetch0(elements + at - 1);
                }
            }

            foreach (ulong hash in hashes)
            {
                uint at = slots[ElementHome(hash, mask)] ^ ((uint)hash & ~(uint)mask);
                if (at - 1 < (uint)mask)
                {
                    Sse.Prefetch0(bytes + elements[at - 1].Start);
                }
            }
        }
    }

    /// <summary>Folds a row of <paramref name="values"/> into the rows that end at <paramref name="node"/>, and nothing else.</summary>
    internal void FoldEnding(int node, ReadOnlySpan<Int128> values)
    {
        _nodes[node].EndingRows++;
        Span<Int128> ending = EndingSums(node);
        for (int m = 0; m < ending.Length; m++)
        {
            ending[m] += values[m];
        }
    }

    /// <summary>
    /// Adds <paramref name="rows"/> and <paramref name="sums"/> to the rows through <paramref name="node"/>, and, with
    /// <paramref name="ending"/>, to those that end at it: a tree of states folded in, a node at a time, where a row folds
    /// every node of its path.
    /// </summary>
    internal void Add(int node, long rows, ReadOnlySpan<Int128> sums, bool ending)
    {
        if (ending)
        {
            _nodes[node].EndingRows += rows;
            Span<Int128> into = EndingSums(node);
            for (int m = 0; m < into.Length; m++)
            {
                into[m] += sums[m];
            }

            return;
        }

        _nodes[node].Rows += rows;
        Span<Int128> through = Sums(node);
        for (int m = 0; m < through.Length; m++)
        {
            through[m] += sums[m];
        }
    }

    /// <summary>The node's parent; -1 for the root.</summary>
    internal int Parent(int node) => _nodes[node].Parent;

    /// <summary>The hash of the node's path, chained from the root's: the same for the same path in any table.</summary>
    internal ulong PathHash(int node) => _nodes[node].Hash;

    /// <summary>The number of the node's element; the root has none, and is read for none.</summary>
    internal int NumberOf(int node) => _nodes[node].Element;

    /// <summary>The bytes of the node's element: for each list of the key, its validity, its length and its bytes.</summary>
    internal ReadOnlySpan<byte> Element(int node) => ElementBytes(_nodes[node].Element);

    /// <summary>The bytes of element <paramref name="number"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> ElementBytes(int number)
    {
        ref readonly ElementRecord held = ref _elements[number];
        return _bytes.AsSpan(held.Start, held.Length);
    }

    /// <summary>The rows through the node.</summary>
    internal long Rows(int node) => _nodes[node].Rows;

    /// <summary>The rows whose lists end at the node.</summary>
    internal long EndingRows(int node) => _nodes[node].EndingRows;

    /// <summary>The sums of the measures over the rows through the node.</summary>
    internal Span<Int128> Sums(int node) => _sums.AsSpan(node * _measures, _measures);

    /// <summary>The sums of the measures over the rows whose lists end at the node.</summary>
    internal Span<Int128> EndingSums(int node) => _endingSums.AsSpan(node * _measures, _measures);

    /// <summary>The child of <paramref name="parent"/> whose element is of bytes <paramref name="element"/>, made when there is none.</summary>
    internal int Child(int parent, ReadOnlySpan<byte> element) => Child(parent, Number(element));

    /// <summary>The child of <paramref name="parent"/> whose element is number <paramref name="element"/>, made when there is none.</summary>
    internal int Child(int parent, int element) => Child(parent, HashOf(_nodes[parent].Hash, _elements[element].Hash), element);

    /// <summary><see cref="Child(int, int)"/>, the child's path hash known (<see cref="HashOf(ulong, ulong)"/>).</summary>
    internal int Child(int parent, ulong hash, int element)
    {
        int node = Probe(parent, hash, element, out int slot);
        if (node >= 0)
        {
            return node;
        }

        int mask = _slots.Length - 1;
        if (((slot - Home(hash, mask)) & mask) >= MaxProbes && _spread == 0)
        {
            SpreadNodes();
            return Child(parent, hash, element);
        }

        return Add(parent, hash, element, slot);
    }

    /// <summary>
    /// Folds <paramref name="other"/> into this table: its elements numbered here, then its nodes one by one in the order it made
    /// them, a parent before its children, each found here by its parent's node here and its element's number, made when absent.
    /// Both <see cref="MergedNodes"/> asked for at a time, by their hashes, which are the same here. The other finds no path
    /// after: the arrays it found its nodes and its elements by hold where each is here.
    /// </summary>
    /// <param name="other">The table folded in.</param>
    /// <param name="room">What the table asks before it grows; null for one that grows as it must.</param>
    /// <returns>The nodes folded, the first of the other's: all of them unless the room lacked.</returns>
    internal int Merge(PrefixTable other, PrefixRoom? room = null)
    {
        Span<int> into = MemoryMarshal.Cast<uint, int>(other._slots.AsSpan(0, other._count));
        Span<int> numbers = MemoryMarshal.Cast<uint, int>(other._elementSlots.AsSpan(0, other._elementCount));
        Span<ulong> hashes = stackalloc ulong[MergedNodes];
        for (int start = 0; start < other._elementCount; start += MergedNodes)
        {
            int end = Math.Min(start + MergedNodes, other._elementCount);
            long bytes = 0;
            for (int element = start; element < end; element++)
            {
                hashes[element - start] = other._elements[element].Hash;
                bytes += other._elements[element].Length;
            }

            ReadOnlySpan<ulong> asked = hashes[..(end - start)];
            FetchElements(asked);
            if (room?.For(GrowthFor(0, asked.Length, bytes)) == false && !room.For(GrowthForElements(other, start, end)))
            {
                return 0;
            }

            for (int element = start; element < end; element++)
            {
                numbers[element] = Number(hashes[element - start], other.ElementBytes(element));
            }

            room?.Taken();
        }

        into[0] = 0;
        Add(0, other, 0);
        for (int start = 1; start < other._count; start += MergedNodes)
        {
            int end = Math.Min(start + MergedNodes, other._count);
            for (int node = start; node < end; node++)
            {
                hashes[node - start] = other._nodes[node].Hash;
            }

            ReadOnlySpan<ulong> asked = hashes[..(end - start)];
            Fetch(asked);
            if (room?.For(GrowthFor(asked.Length, 0, 0)) == false && !room.For(GrowthFor(NotHeld(asked), 0, 0)))
            {
                return start;
            }

            for (int node = start; node < end; node++)
            {
                ref readonly Node held = ref other._nodes[node];
                int here = Child(into[held.Parent], hashes[node - start], numbers[held.Element]);
                into[node] = here;
                Add(here, other, node);
            }

            room?.Taken();
        }

        return other._count;
    }

    /// <summary>What elements [<paramref name="start"/>, <paramref name="end"/>) of <paramref name="other"/> grow the table by, those it holds left out.</summary>
    private long GrowthForElements(PrefixTable other, int start, int end)
    {
        int lacking = 0;
        long bytes = 0;
        for (int element = start; element < end; element++)
        {
            if (!HoldsElement(other._elements[element].Hash))
            {
                lacking++;
                bytes += other._elements[element].Length;
            }
        }

        return GrowthFor(0, lacking, bytes);
    }

    /// <summary>How many of <paramref name="hashes"/> are the path hash of no node.</summary>
    internal int NotHeld(ReadOnlySpan<ulong> hashes)
    {
        int lacking = 0;
        foreach (ulong hash in hashes)
        {
            lacking += HoldsPath(hash) ? 0 : 1;
        }

        return lacking;
    }

    /// <summary>The rows and the sums of the first <paramref name="nodes"/> nodes back to none, their paths kept: another table holds them.</summary>
    internal void Zero(int nodes)
    {
        for (int node = 0; node < nodes; node++)
        {
            _nodes[node].Rows = 0;
            _nodes[node].EndingRows = 0;
        }

        _sums.AsSpan(0, nodes * _measures).Clear();
        _endingSums.AsSpan(0, nodes * _measures).Clear();
    }

    private const uint None = uint.MaxValue;

    /// <summary>
    /// Links each node to its first child and to its next sibling, siblings in the order of their elements
    /// (<see cref="CompareElements"/>), for <see cref="Write"/>: in the arrays the nodes and the elements were found by, which
    /// find none until the table is cleared.
    /// </summary>
    internal void Link(int lists)
    {
        Span<uint> order = _elementSlots.AsSpan(0, _elementCount);
        Span<uint> heads = _elementSlots.AsSpan(_elementCount, _elementCount);
        for (int element = 0; element < order.Length; element++)
        {
            order[element] = (uint)element;
        }

        order.Sort(new ElementOrder(this, lists));
        heads.Fill(None);

        // The nodes of each element, then, from the last element to the first, each node put before its parent's children.
        Span<uint> children = _slots.AsSpan(0, _count);
        Span<uint> next = _slots.AsSpan(_count, _count);
        children.Fill(None);
        next[0] = None;
        for (int node = 1; node < _count; node++)
        {
            ref uint head = ref heads[_nodes[node].Element];
            next[node] = head;
            head = (uint)node;
        }

        for (int rank = order.Length - 1; rank >= 0; rank--)
        {
            for (uint node = heads[(int)order[rank]]; node != None;)
            {
                uint following = next[(int)node];
                ref uint first = ref children[_nodes[(int)node].Parent];
                next[(int)node] = first;
                first = node;
                node = following;
            }
        }
    }

    /// <summary>The bytes of a node's record in a run, its element's bytes after them.</summary>
    internal static int RecordBytes(int measures) => (2 * sizeof(int)) + (2 * sizeof(long)) + (2 * measures * 16);

    /// <summary>
    /// Writes the nodes to <paramref name="buffer"/> from <paramref name="node"/>, of <paramref name="depth"/>, until its page
    /// is full: a parent before its children, siblings in order, once linked (<see cref="Link"/>).
    /// </summary>
    /// <returns>The node to go on from, of <paramref name="depth"/> then; -1 past the last.</returns>
    internal int Write(int node, ref int depth, SpillBuffer buffer)
    {
        ReadOnlySpan<uint> children = _slots.AsSpan(0, _count);
        ReadOnlySpan<uint> next = _slots.AsSpan(_count, _count);
        while (node >= 0 && !buffer.Full)
        {
            ref readonly Node held = ref _nodes[node];
            Record(buffer, depth, held.Rows, held.EndingRows, Sums(node), EndingSums(node), node == 0 ? default : ElementBytes(held.Element));
            if (children[node] != None)
            {
                node = (int)children[node];
                depth++;
                continue;
            }

            while (node > 0 && next[node] == None)
            {
                node = _nodes[node].Parent;
                depth--;
            }

            node = node == 0 ? -1 : (int)next[node];
        }

        return node;
    }

    /// <summary>A node's record: its depth, its element's length, its rows and sums, then the element's bytes.</summary>
    internal static void Record(
        SpillBuffer buffer, int depth, long rows, long endingRows, ReadOnlySpan<Int128> sums, ReadOnlySpan<Int128> endingSums, ReadOnlySpan<byte> element)
    {
        Span<byte> record = buffer.Take(RecordBytes(sums.Length) + element.Length);
        MemoryMarshal.Write(record, depth);
        MemoryMarshal.Write(record[4..], element.Length);
        MemoryMarshal.Write(record[8..], rows);
        MemoryMarshal.Write(record[16..], endingRows);
        MemoryMarshal.AsBytes(sums).CopyTo(record[24..]);
        MemoryMarshal.AsBytes(endingSums).CopyTo(record[(24 + (16 * sums.Length))..]);
        element.CopyTo(record[(24 + (32 * sums.Length))..]);
    }

    /// <summary>
    /// The order of two elements of paths of <paramref name="lists"/> lists: each list's element in turn, a null first, then by
    /// its bytes.
    /// </summary>
    internal static int CompareElements(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, int lists)
    {
        for (int c = 0; c < lists; c++)
        {
            bool leftValid = Component(left, c, out ReadOnlySpan<byte> leftBytes);
            bool rightValid = Component(right, c, out ReadOnlySpan<byte> rightBytes);
            int byElement = leftValid != rightValid ? (leftValid ? 1 : -1) : leftBytes.SequenceCompareTo(rightBytes);
            if (byElement != 0)
            {
                return byElement;
            }
        }

        return 0;
    }

    /// <summary>A word that orders elements as <see cref="CompareElements"/> does wherever two of them differ: the first list's, a null's 0, then its first bytes.</summary>
    internal static ulong Lead(ReadOnlySpan<byte> element)
    {
        if (element.IsEmpty || !Component(element, 0, out ReadOnlySpan<byte> bytes))
        {
            return 0;
        }

        Span<byte> lead = stackalloc byte[sizeof(ulong)];
        lead.Clear();
        lead[0] = 1;
        bytes[..Math.Min(bytes.Length, 7)].CopyTo(lead[1..]);
        return BinaryPrimitives.ReadUInt64BigEndian(lead);
    }

    private readonly struct ElementOrder(PrefixTable table, int lists) : System.Collections.Generic.IComparer<uint>
    {
        public int Compare(uint x, uint y) => x == y ? 0 : CompareElements(table.ElementBytes((int)x), table.ElementBytes((int)y), lists);
    }

    /// <summary>The nodes of another table asked for at a time, their hashes on the stack.</summary>
    private const int MergedNodes = 256;

    /// <summary>A block under the question's memory, or counted in the writer's account.</summary>
    private Block<T> Rent<T>(int length)
        where T : unmanaged =>
        _account is { } account ? Blocks.Rent<T>(account, length) : Blocks.RentOn<T>(_memory, Step, length);

    /// <summary>A block <see cref="Rent{T}"/> handed out, given back where it was counted.</summary>
    private void Give<T>(Block<T> block)
        where T : unmanaged
    {
        if (_account is { } account)
        {
            Blocks.Return(account, block);
        }
        else
        {
            Blocks.Return(_memory, block);
        }
    }

    private void Add(int here, PrefixTable other, int node)
    {
        _nodes[here].Rows += other._nodes[node].Rows;
        _nodes[here].EndingRows += other._nodes[node].EndingRows;
        Span<Int128> sums = Sums(here);
        Span<Int128> ending = EndingSums(here);
        ReadOnlySpan<Int128> theirs = other.Sums(node);
        ReadOnlySpan<Int128> theirEnding = other.EndingSums(node);
        for (int m = 0; m < _measures; m++)
        {
            sums[m] += theirs[m];
            ending[m] += theirEnding[m];
        }
    }

    /// <summary>Gives every block back.</summary>
    internal void Release()
    {
        Give(_nodes);
        Give(_sums);
        Give(_endingSums);
        Give(_slots);
        Give(_elements);
        Give(_elementSlots);
        Give(_bytes);
        _nodes = default;
        _sums = default;
        _endingSums = default;
        _slots = default;
        _elements = default;
        _elementSlots = default;
        _bytes = default;
        _count = 0;
        _elementCount = 0;
    }

    /// <summary>Whether a node landed <see cref="MaxProbes"/> slots past its own, and the table places its nodes by a hash of the process's.</summary>
    internal bool Spread => _spread != 0;

    /// <summary>The slot a node of path hash <paramref name="hash"/> starts its probe at, the slots <paramref name="mask"/> + 1.</summary>
    private int Home(ulong hash, int mask) => _spread == 0 ? (int)hash & mask : (int)((hash * _spread) >> _shift);

    /// <summary>Places every node again, by the high bits of its hash times <see cref="Odd"/>.</summary>
    private void SpreadNodes()
    {
        _spread = Odd;
        _slots.AsSpan().Clear();
        Place();
    }

    /// <summary>What the slot of node <paramref name="node"/>, of path hash <paramref name="hash"/>, holds.</summary>
    private static uint SlotOf(ulong hash, int node, int mask) => ((uint)(hash >> 32) & ~(uint)mask) | (uint)(node + 1);

    /// <summary>
    /// Places every node but the root in the slots, cleared, in the order they came. The slots lie anywhere in an array past the
    /// caches: each is asked for <see cref="PlacedAhead"/> nodes before its own is placed.
    /// </summary>
    private void Place()
    {
        Span<uint> slots = _slots.AsSpan();
        ReadOnlySpan<Node> nodes = _nodes.AsSpan(0, _count);
        _shift = 64 - BitOperations.Log2((uint)slots.Length);
        int mask = slots.Length - 1;
        for (int node = 1; node < nodes.Length; node++)
        {
            if (node + PlacedAhead < nodes.Length)
            {
                Ask(ref slots[Home(nodes[node + PlacedAhead].Hash, mask)]);
            }

            ulong hash = nodes[node].Hash;
            int slot = Home(hash, mask);
            while (slots[slot] != 0)
            {
                slot = (slot + 1) & mask;
            }

            slots[slot] = SlotOf(hash, node, mask);
        }
    }

    /// <summary>How far ahead of the node or the element placed a slot is asked for.</summary>
    private const int PlacedAhead = 16;

    /// <summary>Asks the caches for the line of <paramref name="slot"/>.</summary>
    private static unsafe void Ask(ref uint slot)
    {
        if (Sse.IsSupported)
        {
            Sse.Prefetch0(Unsafe.AsPointer(ref slot));
        }
    }

    /// <summary>The nodes a table of <paramref name="nodes"/> grows to, or a refusal past <see cref="MostNodes"/>.</summary>
    internal static int NodesAfter(int nodes) => NodesAfter(nodes, MostNodes);

    private static int NodesAfter(int nodes, int most) => nodes < most ? 2 * nodes : throw TooMany();

    /// <summary>
    /// The bytes a block of <paramref name="length"/> bytes, <paramref name="used"/> of them used, grows to, to take
    /// <paramref name="more"/>; a refusal past what an array of the pool holds.
    /// </summary>
    internal static int BytesAfter(int length, int used, int more)
    {
        long needed = (long)used + more;
        return needed <= Array.MaxLength ? (int)Math.Min(Array.MaxLength, Math.Max(2L * length, needed)) : throw TooMany();
    }

    private static VortexUnsupportedException TooMany() => new VortexUnsupportedException(
        "prefixes past 2^29 nodes or 2 GB of elements",
        ComponentKind.Feature,
        "The prefixes of a group by of lists, and the paths of a list a writer keeps, are numbered by 32-bit integers in one "
        + "table: it holds 536,870,912 of them at most, and 2 GB of their elements' bytes. Group by fewer or shorter lists at "
        + "once, or filter the rows first.");

    private int Add(int parent, ulong hash, int element, int slot)
    {
        if (_count == _room)
        {
            GrowNodes();
            return Child(parent, hash, element);
        }

        int node = _count++;
        _nodes[node] = new Node { Hash = hash, Parent = parent, Element = element };
        Sums(node).Clear();
        EndingSums(node).Clear();
        _slots[slot] = SlotOf(hash, node, _slots.Length - 1);
        return node;
    }

    private int AddElement(ulong hash, ReadOnlySpan<byte> element, int slot)
    {
        if (_elementCount == _elementRoom)
        {
            GrowElements();
            return Number(hash, element);
        }

        if (element.Length > _bytes.Length - _used)
        {
            _bytes = Grown(_bytes, BytesAfter(_bytes.Length, _used, element.Length), _used);
        }

        int number = _elementCount++;
        element.CopyTo(_bytes.AsSpan(_used, element.Length));
        _elements[number] = new ElementRecord { Hash = hash, Start = _used, Length = element.Length };
        _used += element.Length;
        _elementSlots[slot] = ElementSlotOf(hash, number, _elementSlots.Length - 1);
        return number;
    }

    /// <summary>What the slot of element <paramref name="number"/>, of hash <paramref name="hash"/>, holds.</summary>
    private static uint ElementSlotOf(ulong hash, int number, int mask) => ((uint)hash & ~(uint)mask) | (uint)(number + 1);

    /// <summary>The elements' records and slots doubled, one array at a time as the nodes' are (<see cref="GrowNodes"/>).</summary>
    private void GrowElements()
    {
        int capacity = NodesAfter(_elementRoom);
        _elements = _elements.Length >= capacity ? _elements : Grown(_elements, capacity, _elementCount);
        if (_elementSlots.Length < 2 * capacity)
        {
            Block<uint> slots = Rent<uint>(2 * capacity);
            Give(_elementSlots);
            _elementSlots = slots;
            PlaceElements();
        }

        _elementRoom = capacity;
    }

    /// <summary>Places every element in the slots, as <see cref="Place"/> does the nodes.</summary>
    private void PlaceElements()
    {
        Span<uint> slots = _elementSlots.AsSpan();
        ReadOnlySpan<ElementRecord> elements = _elements.AsSpan(0, _elementCount);
        slots.Clear();
        int mask = slots.Length - 1;
        for (int number = 0; number < elements.Length; number++)
        {
            if (number + PlacedAhead < elements.Length)
            {
                Ask(ref slots[ElementHome(elements[number + PlacedAhead].Hash, mask)]);
            }

            ulong hash = elements[number].Hash;
            int slot = ElementHome(hash, mask);
            while (slots[slot] != 0)
            {
                slot = (slot + 1) & mask;
            }

            slots[slot] = ElementSlotOf(hash, number, mask);
        }
    }

    private void GrowNodes()
    {
        int capacity = NodesAfter(_room, _mostNodes);
        if ((long)capacity * _measures > Array.MaxLength)
        {
            throw TooMany();
        }

        // One array at a time, each rented before the one it replaces is given back, so that the growth holds the new table
        // and one old array at most, not the old table whole beside the new, the largest first. The table's room is what it
        // was until all of them have grown, so that a refusal on the way leaves a table whose every array holds its nodes, some
        // already grown, which the next growth keeps, and nothing given back that the table still names.
        int sumsLength = Math.Max(1, capacity * _measures);
        _nodes = _nodes.Length >= capacity ? _nodes : Grown(_nodes, capacity, _count);
        _sums = _sums.Length >= sumsLength ? _sums : Grown(_sums, sumsLength, _count * _measures);
        _endingSums = _endingSums.Length >= sumsLength ? _endingSums : Grown(_endingSums, sumsLength, _count * _measures);

        // Half full at most: the slots twice the nodes, every node placed again.
        if (_slots.Length < 2 * capacity)
        {
            Block<uint> slots = Rent<uint>(2 * capacity);
            Give(_slots);
            _slots = slots;
            _slots.AsSpan().Clear();
            Place();
        }

        _room = capacity;
    }

    private Block<T> Grown<T>(Block<T> block, int capacity, int used)
        where T : unmanaged => Moved(block, Rent<T>(capacity), used);

    /// <summary><paramref name="into"/>, the first <paramref name="used"/> elements of <paramref name="block"/> copied in, and <paramref name="block"/> given back.</summary>
    private Block<T> Moved<T>(Block<T> block, Block<T> into, int used)
        where T : unmanaged
    {
        block.AsSpan(0, used).CopyTo(into.AsSpan(0, used));
        Give(block);
        return into;
    }

    /// <summary>A node: the hash of its path, its rows, those that end at it, its parent and its element's number.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 32)]
    private struct Node
    {
        internal ulong Hash;
        internal long Rows;
        internal long EndingRows;
        internal int Parent;
        internal int Element;
    }

    /// <summary>An element: the hash of its bytes, and where they lie.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 16)]
    private struct ElementRecord
    {
        internal ulong Hash;
        internal int Start;
        internal int Length;
    }

    /// <summary>
    /// Reads the element of list <paramref name="component"/> out of a node's element bytes: whether it is valid, and its
    /// bytes, the components laid one after another as <see cref="Composer"/> writes them.
    /// </summary>
    internal static bool Component(ReadOnlySpan<byte> element, int component, out ReadOnlySpan<byte> bytes)
    {
        int at = 0;
        for (int c = 0; ; c++)
        {
            bool valid = element[at] != 0;
            int length = BinaryPrimitives.ReadInt32LittleEndian(element[(at + 1)..]);
            if (c == component)
            {
                bytes = element.Slice(at + 5, length);
                return valid;
            }

            at += 5 + length;
        }
    }

    /// <summary>
    /// Writes the elements of <paramref name="lists"/> lists, at <paramref name="at0"/>, <paramref name="at1"/> and
    /// <paramref name="at2"/> of them, as a path's element, from <paramref name="start"/> of <paramref name="into"/>, grown to
    /// hold it, what it held before that kept: its bytes' count.
    /// </summary>
    internal static int Compose(
        ref ScratchBlock<byte> into, int start, int at0, int at1, int at2, in PrefixList first, in PrefixList second, in PrefixList third, int lists)
    {
        bool valid0 = first.Element(at0, out ReadOnlySpan<byte> bytes0);
        ReadOnlySpan<byte> bytes1 = default;
        ReadOnlySpan<byte> bytes2 = default;
        bool valid1 = lists > 1 && second.Element(at1, out bytes1);
        bool valid2 = lists > 2 && third.Element(at2, out bytes2);
        int size = Composer.Size(bytes0.Length) + (lists > 1 ? Composer.Size(bytes1.Length) : 0) + (lists > 2 ? Composer.Size(bytes2.Length) : 0);
        Scratch.GrowKeeping(ref into, checked(start + size));
        Composer composer = new Composer(into.AsSpan(start, size));
        composer.Add(valid0, bytes0);
        if (lists > 1)
        {
            composer.Add(valid1, bytes1);
        }

        if (lists > 2)
        {
            composer.Add(valid2, bytes2);
        }

        return size;
    }

    /// <summary>Writes the elements of one rank of a row's lists as a node's element: each one's validity, length and bytes.</summary>
    internal ref struct Composer
    {
        private Span<byte> _into;
        private int _at;

        internal Composer(Span<byte> into)
        {
            _into = into;
            _at = 0;
        }

        /// <summary>The bytes written so far.</summary>
        internal readonly ReadOnlySpan<byte> Written => _into[.._at];

        /// <summary>The bytes a component of <paramref name="length"/> bytes takes.</summary>
        internal static int Size(int length) => 5 + length;

        internal void Add(bool valid, ReadOnlySpan<byte> bytes)
        {
            _into[_at] = valid ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt32LittleEndian(_into[(_at + 1)..], valid ? bytes.Length : 0);
            if (valid)
            {
                bytes.CopyTo(_into[(_at + 5)..]);
            }

            _at += 5 + (valid ? bytes.Length : 0);
        }
    }
}

/// <summary>
/// The path of the row folded last, a node a level from its root down, and what the rows through each level gave since it
/// was opened: a row adds itself to its deepest level alone, and a level closed, as the next row's path leaves it, adds what
/// it holds to its node's rows and hands it to the level above. A row that takes up the last one's path writes no node it
/// shares with it, and each node is written once for the run of rows that pass through it.
/// </summary>
internal sealed class PathStack(int measures)
{
    private ScratchBlock<int> _nodes;
    private ScratchBlock<long> _rows;
    private ScratchBlock<Int128> _sums;

    /// <summary>The levels open, the path's root the first.</summary>
    internal int Levels { get; private set; }

    /// <summary>The node of level <paramref name="level"/>.</summary>
    internal int NodeAt(int level) => _nodes[level];

    /// <summary>The node of the deepest level.</summary>
    internal int Top => _nodes[Levels - 1];

    // The levels every array holds room for: the pool sizes each by its bytes, so their lengths differ.
    private int _room;

    /// <summary>Makes room for <paramref name="more"/> levels below the deepest, so that pushing them grows nothing.</summary>
    internal void Reserve(int more)
    {
        int levels = Levels + Math.Max(more, 1);
        if (levels <= _room)
        {
            return;
        }

        Scratch.GrowKeeping(ref _nodes, levels);
        Scratch.GrowKeeping(ref _rows, levels);
        Scratch.GrowKeeping(ref _sums, Math.Max(1, levels * measures));
        _room = Math.Min(Math.Min(_nodes.Length, _rows.Length), measures == 0 ? int.MaxValue : _sums.Length / measures);
    }

    /// <summary>Opens a level below the deepest for <paramref name="node"/>, which nothing has passed through yet.</summary>
    internal void Push(int node)
    {
        int level = Levels;
        if (level >= _room)
        {
            Reserve(1);
        }

        _nodes[level] = node;
        _rows[level] = 0;
        _sums.AsSpan(level * measures, measures).Clear();
        Levels = level + 1;
    }

    /// <summary>A row through every open level: added to the deepest, which hands it up as it closes.</summary>
    internal void Add(ReadOnlySpan<Int128> values)
    {
        int level = Levels - 1;
        _rows[level]++;
        Span<Int128> sums = _sums.AsSpan(level * measures, measures);
        for (int m = 0; m < sums.Length; m++)
        {
            sums[m] += values[m];
        }
    }

    /// <summary>Closes the levels past the first <paramref name="keep"/>, the deepest first, each one's rows and sums added to its node and to the level above.</summary>
    internal void CloseTo(PrefixTable table, int keep)
    {
        for (int level = Levels - 1; level >= keep; level--)
        {
            long rows = _rows[level];
            if (rows == 0)
            {
                continue;
            }

            ReadOnlySpan<Int128> sums = _sums.AsSpan(level * measures, measures);
            table.Add(_nodes[level], rows, sums, ending: false);
            if (level > 0)
            {
                _rows[level - 1] += rows;
                Span<Int128> above = _sums.AsSpan((level - 1) * measures, measures);
                for (int m = 0; m < above.Length; m++)
                {
                    above[m] += sums[m];
                }
            }
        }

        Levels = Math.Min(Levels, keep);
    }

    internal void Release()
    {
        Scratch.Return(ref _nodes);
        Scratch.Return(ref _rows);
        Scratch.Return(ref _sums);
        Levels = 0;
        _room = 0;
    }
}

/// <summary>
/// A column of text, binary or numbers as a batch holds it, a row's value read as bytes: text or binary by their views,
/// numbers at their width, little-endian. What names a path's emitter.
/// </summary>
internal ref struct PrefixValues
{
    private readonly BytesBlock _texts;
    private readonly ReadOnlySpan<ulong> _validity;
    private readonly ReadOnlySpan<byte> _numbers;
    private readonly int _width;

    /// <summary>
    /// The values of <paramref name="canonical"/>, a node in canonical form, under <paramref name="validity"/> read already:
    /// what reads the arena alone, and may run beside other readers of it while the batch is written.
    /// </summary>
    internal PrefixValues(CanonicalArena arena, int canonical, ReadOnlySpan<ulong> validity)
    {
        _validity = validity;
        ref readonly CanonicalRecord record = ref arena.RecordRef(canonical);
        if (record.Kind == CanonicalKind.VarBinView)
        {
            _texts = BytesBlock.Over(arena, record.BufferA.Span, record.DataBufferStart, record.DataBufferCount, record.Length);
            _width = 0;
            _numbers = default;
        }
        else
        {
            _texts = default;
            _width = record.PType.ByteWidth();
            _numbers = record.BufferA.Span;
        }
    }

    internal PrefixValues(CanonicalArena arena, int node)
    {
        int canonical = EncodedForms.Canonical(arena, node);
        CanonicalNode values = arena.GetNode(canonical);
        if (values.Kind == CanonicalKind.VarBinView)
        {
            _texts = BytesBlock.Canonical(arena, canonical, out _validity);
            _width = 0;
            _numbers = default;
        }
        else if (values.Kind == CanonicalKind.Primitive)
        {
            _texts = default;
            _validity = ArenaWords.Validity(arena, canonical);
            _width = values.PType.ByteWidth();
            _numbers = values.Values.Span;
        }
        else
        {
            throw new VortexSchemaException($"A path's emitter is named by text, binary or numbers; this column decodes to {values.Kind}.");
        }
    }

    /// <summary>Whether rows <paramref name="left"/> and <paramref name="right"/> hold the same value: both null, or of the same bytes.</summary>
    internal readonly bool Same(int left, int right)
    {
        bool valid = Value(left, out ReadOnlySpan<byte> a);
        return valid == Value(right, out ReadOnlySpan<byte> b) && ((_width == 0 && valid && _texts.SameView(left, right)) || a.SequenceEqual(b));
    }

    /// <summary>Row <paramref name="row"/>: whether it is valid, and its bytes.</summary>
    internal readonly bool Value(int row, out ReadOnlySpan<byte> bytes)
    {
        bool valid = _validity.IsEmpty || ((_validity[row >> 6] >> (row & 63)) & 1) != 0;
        bytes = !valid ? default : _width == 0 ? _texts[row] : _numbers.Slice(row * _width, _width);
        return valid;
    }
}

/// <summary>
/// One list of a prefix group's key, as a batch holds it: each row's offset and size into its elements, and the elements,
/// text or binary by their views, numbers at their width.
/// </summary>
internal ref struct PrefixList
{
    private readonly ReadOnlySpan<ulong> _validity;
    private readonly ReadOnlySpan<byte> _offsets;
    private readonly ReadOnlySpan<byte> _sizes;
    private readonly PType _offsetPType;
    private readonly PType _sizePType;
    private readonly BytesBlock _texts;
    private readonly ReadOnlySpan<ulong> _elementValidity;
    private readonly ReadOnlySpan<byte> _numbers;
    private readonly int _width;

    /// <summary>
    /// The list <paramref name="list"/> and its elements <paramref name="elements"/>, both in canonical form, under their
    /// validities read already: what reads the arena alone, and may run beside other readers of it while the batch is written.
    /// </summary>
    internal PrefixList(CanonicalArena arena, int list, int elements, ReadOnlySpan<ulong> validity, ReadOnlySpan<ulong> elementValidity)
    {
        CanonicalNode canonical = arena.GetNode(list);
        _validity = validity;
        _offsets = canonical.Offsets.Span;
        _sizes = canonical.Sizes.Span;
        _offsetPType = canonical.OffsetPType;
        _sizePType = canonical.SizePType;
        _elementValidity = elementValidity;
        ref readonly CanonicalRecord values = ref arena.RecordRef(elements);
        if (values.Kind == CanonicalKind.VarBinView)
        {
            _texts = BytesBlock.Over(arena, values.BufferA.Span, values.DataBufferStart, values.DataBufferCount, values.Length);
            _width = 0;
            _numbers = default;
        }
        else
        {
            _texts = default;
            _width = values.PType.ByteWidth();
            _numbers = values.BufferA.Span;
        }
    }

    /// <summary>The canonical forms of list <paramref name="node"/> and of its elements, which may add nodes to the arena; checked to be a list of text, binary or numbers.</summary>
    internal static (int List, int Elements) Canonical(CanonicalArena arena, int node)
    {
        int list = EncodedForms.Canonical(arena, node);
        CanonicalNode canonical = arena.GetNode(list);
        if (canonical.Kind != CanonicalKind.ListView)
        {
            throw new VortexSchemaException($"A key of lists reads a list column; this column decodes to {canonical.Kind}.");
        }

        int elements = EncodedForms.Canonical(arena, canonical.ElementsIndex);
        CanonicalKind kind = arena.RecordRef(elements).Kind;
        return kind is CanonicalKind.VarBinView or CanonicalKind.Primitive
            ? (list, elements)
            : throw new VortexSchemaException($"A key's lists hold text, binary or numbers; this one holds {kind}.");
    }

    internal PrefixList(CanonicalArena arena, int node)
    {
        int list = EncodedForms.Canonical(arena, node);
        CanonicalNode canonical = arena.GetNode(list);
        if (canonical.Kind != CanonicalKind.ListView)
        {
            throw new VortexSchemaException($"A key of lists reads a list column; this column decodes to {canonical.Kind}.");
        }

        _validity = ArenaWords.Validity(arena, list);
        _offsets = canonical.Offsets.Span;
        _sizes = canonical.Sizes.Span;
        _offsetPType = canonical.OffsetPType;
        _sizePType = canonical.SizePType;
        int elements = EncodedForms.Canonical(arena, canonical.ElementsIndex);
        CanonicalNode values = arena.GetNode(elements);
        if (values.Kind == CanonicalKind.VarBinView)
        {
            _texts = BytesBlock.Canonical(arena, elements, out _elementValidity);
            _width = 0;
            _numbers = default;
        }
        else if (values.Kind == CanonicalKind.Primitive)
        {
            _texts = default;
            _elementValidity = ArenaWords.Validity(arena, elements);
            _width = values.PType.ByteWidth();
            _numbers = values.Values.Span;
        }
        else
        {
            throw new VortexSchemaException($"A key's lists hold text, binary or numbers; this one holds {values.Kind}.");
        }
    }

    /// <summary>Whether row <paramref name="row"/>'s list is not null.</summary>
    internal readonly bool IsValid(int row) => _validity.IsEmpty || ((_validity[row >> 6] >> (row & 63)) & 1) != 0;

    /// <summary>Row <paramref name="row"/>'s first element and its count: none for a null row.</summary>
    internal readonly (int Start, int Count) Range(int row)
    {
        if (!_validity.IsEmpty && ((_validity[row >> 6] >> (row & 63)) & 1) == 0)
        {
            return (0, 0);
        }

        return (Read(_offsets, _offsetPType, row), Read(_sizes, _sizePType, row));
    }

    /// <summary>Whether element <paramref name="element"/> is not null.</summary>
    internal readonly bool IsElementValid(int element) =>
        _elementValidity.IsEmpty || ((_elementValidity[element >> 6] >> (element & 63)) & 1) != 0;

    /// <summary>
    /// A word two equal elements of this batch share at best and two different ones never: a text's or a binary's view, a
    /// number's bits. Equal elements may still have two, a text decoded twice into one buffer, a float's two zeros.
    /// </summary>
    internal readonly UInt128 Identity(int element) => _width switch
    {
        0 => _texts.ViewAt(element),
        1 => _numbers[element],
        2 => BinaryPrimitives.ReadUInt16LittleEndian(_numbers[(element * 2)..]),
        4 => BinaryPrimitives.ReadUInt32LittleEndian(_numbers[(element * 4)..]),
        _ => BinaryPrimitives.ReadUInt64LittleEndian(_numbers[(element * 8)..]),
    };

    /// <summary><see cref="Identity"/>, or for a null element a word no valid one has.</summary>
    internal readonly UInt128 Name(int element) => IsElementValid(element) ? Identity(element) : UInt128.MaxValue;

    /// <summary>Whether elements <paramref name="left"/> and <paramref name="right"/> of the batch are equal: both null, or of the same bytes.</summary>
    internal readonly bool Same(int left, int right)
    {
        if (left == right)
        {
            return true;
        }

        // Equal views, as a dictionary decoded makes of a value met again, are equal values with no byte read.
        bool valid = Element(left, out ReadOnlySpan<byte> a);
        return valid == Element(right, out ReadOnlySpan<byte> b) && ((_width == 0 && valid && _texts.SameView(left, right)) || a.SequenceEqual(b));
    }

    /// <summary>
    /// How many of the <paramref name="count"/> elements from <paramref name="left"/> are, one after the other, those from
    /// <paramref name="right"/>, their views or their numbers compared several at once; or, with <paramref name="last"/>, of the
    /// elements before <paramref name="left"/> and before <paramref name="right"/>, from the last back. The element that ends
    /// the run may still be equal, under another view (<see cref="Same"/>). None where some elements may be null.
    /// </summary>
    internal readonly int Alike(int left, int right, int count, bool last)
    {
        if (!_elementValidity.IsEmpty)
        {
            return 0;
        }

        if (left == right)
        {
            return count;
        }

        int width = _width == 0 ? 16 : _width;
        ReadOnlySpan<byte> values = _width == 0 ? _texts.Views : _numbers;
        if (!last)
        {
            return values.Slice(left * width, count * width).CommonPrefixLength(values.Slice(right * width, count * width)) / width;
        }

        ReadOnlySpan<byte> a = values.Slice((left - count) * width, count * width);
        ReadOnlySpan<byte> b = values.Slice((right - count) * width, count * width);
        int end = a.Length;
        while (end >= Vector256<byte>.Count
            && Vector256.Create(a.Slice(end - Vector256<byte>.Count, Vector256<byte>.Count)) == Vector256.Create(b.Slice(end - Vector256<byte>.Count, Vector256<byte>.Count)))
        {
            end -= Vector256<byte>.Count;
        }

        while (end > 0 && a.Slice(end - width, width).SequenceEqual(b.Slice(end - width, width)))
        {
            end -= width;
        }

        return (a.Length - end) / width;
    }

    /// <summary>Element <paramref name="element"/>: whether it is valid, and its bytes.</summary>
    internal readonly bool Element(int element, out ReadOnlySpan<byte> bytes)
    {
        bool valid = _elementValidity.IsEmpty || ((_elementValidity[element >> 6] >> (element & 63)) & 1) != 0;
        bytes = !valid ? default : _width == 0 ? _texts[element] : _numbers.Slice(element * _width, _width);
        return valid;
    }

    /// <summary>An offset or a size: the physical types are a list's, few, and a node's offsets one type throughout.</summary>
    private static int Read(ReadOnlySpan<byte> values, PType ptype, int row) => ptype switch
    {
        PType.U8 => values[row],
        PType.I8 => (sbyte)values[row],
        PType.U16 => MemoryMarshal.Cast<byte, ushort>(values)[row],
        PType.I16 => MemoryMarshal.Cast<byte, short>(values)[row],
        PType.U32 => checked((int)MemoryMarshal.Cast<byte, uint>(values)[row]),
        PType.I32 => MemoryMarshal.Cast<byte, int>(values)[row],
        PType.U64 => checked((int)MemoryMarshal.Cast<byte, ulong>(values)[row]),
        _ => checked((int)MemoryMarshal.Cast<byte, long>(values)[row]),
    };
}
