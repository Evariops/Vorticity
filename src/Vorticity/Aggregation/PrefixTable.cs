using System;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.InteropServices;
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
/// merge finds a node with no rehash of its path. The element's bytes, for each list of the key, a flag of its validity,
/// its length in four bytes and its bytes, lie end to end in one block.
/// </para>
/// <para>
/// Every array is a block of the pool under the question's memory, grown by doubling, given back by <see cref="Release"/>.
/// </para>
/// </remarks>
internal sealed class PrefixTable
{
    private const int FirstNodes = 1 << 10;
    private const string What = "prefix groups";

    private readonly QueryMemory? _memory;
    private readonly int _measures;
    private int _count;
    private Block<int> _parent;
    private Block<ulong> _hash;
    private Block<int> _start;
    private Block<int> _length;
    private Block<long> _rows;
    private Block<long> _endingRows;
    private Block<Int128> _sums;
    private Block<Int128> _endingSums;
    private Block<int> _slots;
    private Block<byte> _bytes;
    private int _used;

    /// <summary>An empty table of <paramref name="measures"/> measures, the root alone, its blocks under <paramref name="memory"/>.</summary>
    internal PrefixTable(int measures, QueryMemory? memory)
    {
        _memory = memory;
        _measures = measures;
        _parent = Blocks.Rent<int>(memory, FirstNodes, What);
        _hash = Blocks.Rent<ulong>(memory, FirstNodes, What);
        _start = Blocks.Rent<int>(memory, FirstNodes, What);
        _length = Blocks.Rent<int>(memory, FirstNodes, What);
        _rows = Blocks.Rent<long>(memory, FirstNodes, What);
        _endingRows = Blocks.Rent<long>(memory, FirstNodes, What);
        _sums = Blocks.Rent<Int128>(memory, Math.Max(1, FirstNodes * measures), What);
        _endingSums = Blocks.Rent<Int128>(memory, Math.Max(1, FirstNodes * measures), What);
        _slots = Blocks.Rent<int>(memory, 2 * FirstNodes, What);
        _slots.AsSpan().Clear();
        _bytes = Blocks.Rent<byte>(memory, 16 * FirstNodes, What);
        _count = 1;
        _parent[0] = -1;
        _hash[0] = 0;
        _start[0] = 0;
        _length[0] = 0;
        _rows[0] = 0;
        _endingRows[0] = 0;
        Sums(0).Clear();
        EndingSums(0).Clear();
    }

    /// <summary>The nodes, the root included.</summary>
    internal int Count => _count;

    /// <summary>The node's parent; -1 for the root.</summary>
    internal int Parent(int node) => _parent[node];

    /// <summary>The bytes of the node's element: for each list of the key, its validity, its length and its bytes.</summary>
    internal ReadOnlySpan<byte> Element(int node) => _bytes.AsSpan(_start[node], _length[node]);

    /// <summary>The rows through the node.</summary>
    internal long Rows(int node) => _rows[node];

    /// <summary>The rows whose lists end at the node.</summary>
    internal long EndingRows(int node) => _endingRows[node];

    /// <summary>The sums of the measures over the rows through the node.</summary>
    internal Span<Int128> Sums(int node) => _sums.AsSpan(node * _measures, _measures);

    /// <summary>The sums of the measures over the rows whose lists end at the node.</summary>
    internal Span<Int128> EndingSums(int node) => _endingSums.AsSpan(node * _measures, _measures);

    /// <summary>The child of <paramref name="parent"/> whose element is <paramref name="element"/>, made when there is none.</summary>
    internal int Child(int parent, ReadOnlySpan<byte> element)
    {
        ulong hash = XxHash3.HashToUInt64(element, unchecked((long)_hash[parent]));
        int mask = _slots.Length - 1;
        int slot = (int)(hash & (ulong)mask);
        while (true)
        {
            int at = _slots[slot];
            if (at == 0)
            {
                return Add(parent, hash, element, slot);
            }

            int node = at - 1;
            if (_hash[node] == hash && _parent[node] == parent && Element(node).SequenceEqual(element))
            {
                return node;
            }

            slot = (slot + 1) & mask;
        }
    }

    /// <summary>Folds a row of <paramref name="values"/>, one a measure, into the node; and into its ending when <paramref name="ends"/>.</summary>
    internal void Fold(int node, ReadOnlySpan<long> values, bool ends)
    {
        _rows[node]++;
        Span<Int128> sums = Sums(node);
        for (int m = 0; m < sums.Length; m++)
        {
            sums[m] += values[m];
        }

        if (ends)
        {
            _endingRows[node]++;
            Span<Int128> ending = EndingSums(node);
            for (int m = 0; m < ending.Length; m++)
            {
                ending[m] += values[m];
            }
        }
    }

    /// <summary>
    /// Folds <paramref name="other"/> into this table, node by node in the order it made them, a parent before its children:
    /// each found here by its parent's node here and its element, made when absent.
    /// </summary>
    internal void Merge(PrefixTable other)
    {
        Block<int> into = Blocks.Rent<int>(_memory, other._count, What);
        try
        {
            into[0] = 0;
            Add(0, other, 0);
            for (int node = 1; node < other._count; node++)
            {
                int here = Child(into[other._parent[node]], other.Element(node));
                into[node] = here;
                Add(here, other, node);
            }
        }
        finally
        {
            Blocks.Return(_memory, into);
        }
    }

    private void Add(int here, PrefixTable other, int node)
    {
        _rows[here] += other._rows[node];
        _endingRows[here] += other._endingRows[node];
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
        Blocks.Return(_memory, _parent);
        Blocks.Return(_memory, _hash);
        Blocks.Return(_memory, _start);
        Blocks.Return(_memory, _length);
        Blocks.Return(_memory, _rows);
        Blocks.Return(_memory, _endingRows);
        Blocks.Return(_memory, _sums);
        Blocks.Return(_memory, _endingSums);
        Blocks.Return(_memory, _slots);
        Blocks.Return(_memory, _bytes);
        _count = 0;
    }

    private int Add(int parent, ulong hash, ReadOnlySpan<byte> element, int slot)
    {
        if (_count == _parent.Length)
        {
            GrowNodes();
            return Child(parent, element);
        }

        if (_used + element.Length > _bytes.Length)
        {
            GrowBytes(element.Length);
        }

        int node = _count++;
        element.CopyTo(_bytes.AsSpan(_used, element.Length));
        _parent[node] = parent;
        _hash[node] = hash;
        _start[node] = _used;
        _length[node] = element.Length;
        _rows[node] = 0;
        _endingRows[node] = 0;
        Sums(node).Clear();
        EndingSums(node).Clear();
        _used += element.Length;
        _slots[slot] = node + 1;
        return node;
    }

    private void GrowNodes()
    {
        int capacity = 2 * _parent.Length;
        _parent = Grown(_parent, capacity, _count);
        _hash = Grown(_hash, capacity, _count);
        _start = Grown(_start, capacity, _count);
        _length = Grown(_length, capacity, _count);
        _rows = Grown(_rows, capacity, _count);
        _endingRows = Grown(_endingRows, capacity, _count);
        _sums = Grown(_sums, Math.Max(1, capacity * _measures), _count * _measures);
        _endingSums = Grown(_endingSums, Math.Max(1, capacity * _measures), _count * _measures);

        // Half full at most: the slots twice the nodes, every node placed again.
        Blocks.Return(_memory, _slots);
        _slots = Blocks.Rent<int>(_memory, 2 * capacity, What);
        _slots.AsSpan().Clear();
        int mask = _slots.Length - 1;
        for (int node = 1; node < _count; node++)
        {
            int slot = (int)(_hash[node] & (ulong)mask);
            while (_slots[slot] != 0)
            {
                slot = (slot + 1) & mask;
            }

            _slots[slot] = node + 1;
        }
    }

    private void GrowBytes(int more)
    {
        int capacity = (int)Math.Min(Array.MaxLength, Math.Max(2L * _bytes.Length, (long)_used + more));
        _bytes = Grown(_bytes, capacity, _used);
    }

    private Block<T> Grown<T>(Block<T> block, int capacity, int used)
        where T : unmanaged
    {
        Block<T> grown = Blocks.Rent<T>(_memory, capacity, What);
        block.AsSpan(0, used).CopyTo(grown.AsSpan(0, used));
        Blocks.Return(_memory, block);
        return grown;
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

    // The elements' codes into the values above, for elements kept as their chunk's dictionary, and the codes' validity.
    private readonly ReadOnlySpan<uint> _codes;
    private readonly ReadOnlySpan<ulong> _codeValidity;
    private readonly bool _coded;

    /// <param name="arena">The batch's arena.</param>
    /// <param name="node">The list column's node.</param>
    /// <param name="codes">
    /// Whether to read elements a decoder kept as their chunk's dictionary by their codes, the values as the dictionary's
    /// entries, rather than gather them: for a reader that finds an element by its <see cref="Identity"/>.
    /// </param>
    internal PrefixList(CanonicalArena arena, int node, bool codes = false)
    {
        int list = EncodedForms.Canonical(arena, node);
        CanonicalNode canonical = arena.GetNode(list);
        if (canonical.Kind != CanonicalKind.ListView)
        {
            throw new VortexSchemaException($"A prefix group's key is a list; this column decodes to {canonical.Kind}.");
        }

        _validity = ArenaWords.Validity(arena, list);
        _offsets = canonical.Offsets.Span;
        _sizes = canonical.Sizes.Span;
        _offsetPType = canonical.OffsetPType;
        _sizePType = canonical.SizePType;
        int elements = canonical.ElementsIndex;
        if (codes && EncodedForms.EncodingOf(arena, elements) == ColumnEncoding.Dictionary)
        {
            _coded = true;
            _codeValidity = ArenaWords.Validity(arena, elements);
            elements = EncodedForms.Dictionary(arena, elements, out _codes);
        }

        elements = EncodedForms.Canonical(arena, elements);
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
            throw new VortexSchemaException($"A prefix group's lists hold text, binary or numbers; this one holds {values.Kind}.");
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
    internal readonly bool IsElementValid(int element)
    {
        if (_coded)
        {
            if (!_codeValidity.IsEmpty && ((_codeValidity[element >> 6] >> (element & 63)) & 1) == 0)
            {
                return false;
            }

            element = (int)_codes[element];
        }

        return _elementValidity.IsEmpty || ((_elementValidity[element >> 6] >> (element & 63)) & 1) != 0;
    }

    /// <summary>
    /// A word two equal elements of this batch share at best and two different ones never: a dictionary's code, a text's or
    /// a binary's view, a number's bits. Equal elements may still have two, a text decoded twice into one buffer, a float's
    /// two zeros.
    /// </summary>
    internal readonly UInt128 Identity(int element) => _coded ? _codes[element] : _width switch
    {
        0 => _texts.ViewAt(element),
        1 => _numbers[element],
        2 => BinaryPrimitives.ReadUInt16LittleEndian(_numbers[(element * 2)..]),
        4 => BinaryPrimitives.ReadUInt32LittleEndian(_numbers[(element * 4)..]),
        _ => BinaryPrimitives.ReadUInt64LittleEndian(_numbers[(element * 8)..]),
    };

    /// <summary>Element <paramref name="element"/>: whether it is valid, and its bytes.</summary>
    internal readonly bool Element(int element, out ReadOnlySpan<byte> bytes)
    {
        if (!IsElementValid(element))
        {
            bytes = default;
            return false;
        }

        int value = _coded ? (int)_codes[element] : element;
        bytes = _width == 0 ? _texts[value] : _numbers.Slice(value * _width, _width);
        return true;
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
