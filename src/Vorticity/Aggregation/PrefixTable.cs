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
/// A node is found by its parent and its element's bytes: an open-addressing table over the hash of the parent's hash and the
/// element's bytes, a hash that depends on the path alone, so that two tables of the same paths hash their nodes alike and a
/// merge finds a node with no rehash of its path, and an order breaks its ties by it alike in every run. The element's
/// bytes, for each list of the key, a flag of its validity, its length in four bytes and its bytes, lie end to end in one
/// block.
/// </para>
/// <para>
/// A node is placed by the low bits of its hash. Paths can be built to share them, and so one run of the probe sequence: a
/// node that would land <see cref="MaxProbes"/> slots past its own spreads the table, which places every node again by the
/// high bits of its hash times an odd number drawn once a process, which such paths cannot have been built against. The
/// hashes stay as they are. Until then every node sits closer than that to its own slot, so no lookup probes further: a
/// growth places the nodes again in the order they came, and none lands further than it was.
/// </para>
/// <para>
/// Nodes are numbered by 32-bit integers, and the slots, twice the nodes, double: a table holds 2^29 nodes at most, and
/// 2 GB of their elements' bytes. Past either, it throws a <see cref="VortexUnsupportedException"/> that says so.
/// </para>
/// <para>
/// A node is a record of half a cache line, its element's bytes ending where the next one's start, and a slot holds its
/// number under as many bits of its hash as the number leaves, so that a probe reads a slot, the record of the node it looks
/// for and no other's, and the element. Each of these waited for the one before, in eight arrays, at every element of every
/// row; a caller that knows the hashes of the paths to come, which no node need be found for, asks for all of them first
/// (<see cref="Fetch"/>).
/// </para>
/// <para>
/// Every array is a block of the pool under the question's memory, grown by doubling, given back by <see cref="Release"/>.
/// </para>
/// </remarks>
internal sealed class PrefixTable
{
    private const int FirstNodes = 1 << 10;

    /// <summary>The nodes a table holds at most: twice as many slots, a power of two, are what an array of the pool holds.</summary>
    internal const int MostNodes = 1 << 29;

    private const string What = "prefix groups";

    /// <summary>How far past its own slot a node lands before the table spreads: linear probing at half load keeps its runs far shorter.</summary>
    private const int MaxProbes = 128;

    /// <summary>The odd number a path's hash is multiplied by to place its node once a table spreads, drawn once a process.</summary>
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
        try
        {
            _nodes = Rent<Node>(FirstNodes);
            _sums = Rent<Int128>(Math.Max(1, FirstNodes * measures));
            _endingSums = Rent<Int128>(Math.Max(1, FirstNodes * measures));
            _slots = Rent<uint>(2 * FirstNodes);
            _bytes = Rent<byte>(16 * FirstNodes);
        }
        catch
        {
            // A table refused is no one's to release: the blocks it got go back with the refusal.
            Release();
            throw;
        }

        _slots.AsSpan().Clear();
        _shift = 64 - BitOperations.Log2((uint)_slots.Length);
        _room = FirstNodes;
        _count = 1;
        _nodes[0] = new Node { Parent = -1 };
        Sums(0).Clear();
        EndingSums(0).Clear();
    }

    /// <summary>The nodes, the root included.</summary>
    internal int Count => _count;

    /// <summary>The measures each node sums.</summary>
    internal int Measures => _measures;

    /// <summary>The child of <paramref name="parent"/> whose element is <paramref name="element"/>, -1 when there is none: none is made.</summary>
    internal int Find(int parent, ReadOnlySpan<byte> element) => Probe(parent, HashOf(_nodes[parent].Hash, element), element, out _);

    /// <summary>The hash of the path one element, <paramref name="element"/>, longer than one of hash <paramref name="parent"/>, the root's 0: known with no node found.</summary>
    internal static ulong HashOf(ulong parent, ReadOnlySpan<byte> element) => XxHash3.HashToUInt64(element, unchecked((long)parent));

    /// <summary>The child of <paramref name="parent"/> of path hash <paramref name="hash"/> and element <paramref name="element"/>, -1 for none; the slot the probe ended at.</summary>
    private int Probe(int parent, ulong hash, ReadOnlySpan<byte> element, out int slot)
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
                if (held.Hash == hash && held.Parent == parent && Element(node).SequenceEqual(element))
                {
                    return node;
                }
            }

            slot = (slot + 1) & mask;
        }
    }

    /// <summary>
    /// Asks the caches for what the children of path hashes <paramref name="hashes"/> are found by, the slots of all of them,
    /// then their records, then their elements: nothing for a table a private cache holds.
    /// </summary>
    internal unsafe void Fetch(ReadOnlySpan<ulong> hashes)
    {
        if (!Sse.IsSupported || _count < FetchedNodes)
        {
            return;
        }

        fixed (uint* slots = _slots.AsSpan())
        fixed (Node* nodes = _nodes.AsSpan())
        fixed (byte* bytes = _bytes.AsSpan())
        {
            int mask = _slots.Length - 1;
            foreach (ulong hash in hashes)
            {
                Sse.Prefetch0(slots + Home(hash, mask));
            }

            foreach (ulong hash in hashes)
            {
                uint at = slots[Home(hash, mask)] & (uint)mask;
                Sse.Prefetch0(nodes + Math.Max(at, 1) - 1);
            }

            foreach (ulong hash in hashes)
            {
                uint at = slots[Home(hash, mask)] & (uint)mask;
                Sse.Prefetch0(bytes + nodes[Math.Max(at, 1) - 1].Start);
            }
        }
    }

    /// <summary>The nodes from which the table is past what a private cache holds.</summary>
    private const int FetchedNodes = 1 << 14;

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

    /// <summary>The bytes of the node's element: for each list of the key, its validity, its length and its bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> Element(int node)
    {
        int start = _nodes[node].Start;
        return _bytes.AsSpan(start, (node + 1 < _count ? _nodes[node + 1].Start : _used) - start);
    }

    /// <summary>The rows through the node.</summary>
    internal long Rows(int node) => _nodes[node].Rows;

    /// <summary>The rows whose lists end at the node.</summary>
    internal long EndingRows(int node) => _nodes[node].EndingRows;

    /// <summary>The sums of the measures over the rows through the node.</summary>
    internal Span<Int128> Sums(int node) => _sums.AsSpan(node * _measures, _measures);

    /// <summary>The sums of the measures over the rows whose lists end at the node.</summary>
    internal Span<Int128> EndingSums(int node) => _endingSums.AsSpan(node * _measures, _measures);

    /// <summary>The child of <paramref name="parent"/> whose element is <paramref name="element"/>, made when there is none.</summary>
    internal int Child(int parent, ReadOnlySpan<byte> element) => Child(parent, HashOf(_nodes[parent].Hash, element), element);

    /// <summary><see cref="Child(int, ReadOnlySpan{byte})"/>, the child's path hash known (<see cref="HashOf"/>).</summary>
    internal int Child(int parent, ulong hash, ReadOnlySpan<byte> element)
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
    /// Folds <paramref name="other"/> into this table, node by node in the order it made them, a parent before its children:
    /// each found here by its parent's node here and its element, made when absent, <see cref="MergedNodes"/> asked for at a
    /// time by the hashes of their paths, which are the same here.
    /// </summary>
    internal void Merge(PrefixTable other)
    {
        Block<int> into = Rent<int>(other._count);
        try
        {
            into[0] = 0;
            Add(0, other, 0);
            Span<ulong> hashes = stackalloc ulong[MergedNodes];
            for (int start = 1; start < other._count; start += MergedNodes)
            {
                int end = Math.Min(start + MergedNodes, other._count);
                for (int node = start; node < end; node++)
                {
                    hashes[node - start] = other._nodes[node].Hash;
                }

                Fetch(hashes[..(end - start)]);
                for (int node = start; node < end; node++)
                {
                    int here = Child(into[other._nodes[node].Parent], hashes[node - start], other.Element(node));
                    into[node] = here;
                    Add(here, other, node);
                }
            }
        }
        finally
        {
            Give(into);
        }
    }

    /// <summary>The nodes of another table asked for at a time, their hashes on the stack.</summary>
    private const int MergedNodes = 256;

    /// <summary>A block under the question's memory, or counted in the writer's account.</summary>
    private Block<T> Rent<T>(int length)
        where T : unmanaged =>
        _account is { } account ? Blocks.Rent<T>(account, length) : Blocks.Rent<T>(_memory, length, What);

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
        Give(_bytes);
        _nodes = default;
        _sums = default;
        _endingSums = default;
        _slots = default;
        _bytes = default;
        _count = 0;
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

    /// <summary>Places every node but the root in the slots, cleared, in the order they came.</summary>
    private void Place()
    {
        _shift = 64 - BitOperations.Log2((uint)_slots.Length);
        int mask = _slots.Length - 1;
        for (int node = 1; node < _count; node++)
        {
            ulong hash = _nodes[node].Hash;
            int slot = Home(hash, mask);
            while (_slots[slot] != 0)
            {
                slot = (slot + 1) & mask;
            }

            _slots[slot] = SlotOf(hash, node, mask);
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

    private int Add(int parent, ulong hash, ReadOnlySpan<byte> element, int slot)
    {
        if (_count == _room)
        {
            GrowNodes();
            return Child(parent, hash, element);
        }

        if (element.Length > _bytes.Length - _used)
        {
            GrowBytes(element.Length);
        }

        int node = _count++;
        element.CopyTo(_bytes.AsSpan(_used, element.Length));
        _nodes[node] = new Node { Hash = hash, Parent = parent, Start = _used };
        Sums(node).Clear();
        EndingSums(node).Clear();
        _used += element.Length;
        _slots[slot] = SlotOf(hash, node, _slots.Length - 1);
        return node;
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

    private void GrowBytes(int more)
    {
        _bytes = Grown(_bytes, BytesAfter(_bytes.Length, _used, more), _used);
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

    /// <summary>A node: the hash of its path, its rows, those that end at it, its parent and where its element's bytes start.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 32)]
    private struct Node
    {
        internal ulong Hash;
        internal long Rows;
        internal long EndingRows;
        internal int Parent;
        internal int Start;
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
