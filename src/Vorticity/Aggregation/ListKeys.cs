using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// A key of one list column, of text, binary or numbers: two lists are one key when they hold as many elements, equal one
/// by one as the file stores them, a null element equal to a null alone; a null list is a group of its own, apart from the
/// empty list.
/// </summary>
/// <remarks>
/// <para>
/// Each distinct element is numbered once, in a table of their bytes, and a row's key is the numbers of its elements, -1 for
/// a null: the lists of a stack are a few hundred bytes of numbers where their texts were kilobytes. An element is found by
/// its view first, in a table of the views the batch has met: a dictionary's values decoded share their views, so a batch
/// reads the bytes of each distinct element once. A row whose numbers are the row before's takes its group without a lookup.
/// </para>
/// <para>
/// A group's hash is folded from its elements' hashes, each of their bytes, so that one list hashes alike in every lane
/// whatever its numbers there: the merge and the parts read it, and a lane's numbers are translated into another's by the
/// elements' bytes. The keys order as their elements do, one by one, each by its bytes, a value before a null and a list
/// before the lists it starts; a number's bytes are big-endian with the sign flipped, the whole word for a negative float,
/// so that they order as its value. A float is held as a key holds one (<see cref="FloatKey"/>): either zero as +0, every
/// NaN as the one.
/// </para>
/// </remarks>
internal sealed class ListKeys : GroupKeys
{
    /// <summary>The number a null element takes.</summary>
    private const int NullElement = -1;

    /// <summary>What a null element adds to its list's hash.</summary>
    private const ulong NullHash = 0x9E3779B97F4A7C15;

    /// <summary>The slots of the table of the views a batch has met, at most: half of them filled, a lookup finds its slot in a few.</summary>
    private const int MostSeen = 1 << 14;

    private readonly ColumnShape _shape;
    private readonly bool _numbers;
    private readonly bool _float;
    private readonly bool _signed;
    private readonly int _width;
    private readonly TableArrays _account;

    // The groups, by the numbers of their elements; the elements, by their bytes; each one's hash, the same in every lane.
    private readonly ByteKeyTable _table;
    private readonly ByteKeyTable _elements;
    private Block<ulong> _groupHashes = Buffers.Blocks.Allocate<ulong>(16);
    private Block<ulong> _elementHashes = Buffers.Blocks.Allocate<ulong>(16);
    private int _null = -1;

    // The views the batch has met, and their numbers plus one, zero for a free slot; cleared at every batch.
    private Block<UInt128> _seenViews;
    private Block<int> _seenNumbers;
    private int _seen;

    // The row before's numbers and views and the current row's, swapped from row to row.
    private ScratchBlock<int> _current;
    private ScratchBlock<int> _last;
    private ScratchBlock<UInt128> _currentViews;
    private ScratchBlock<UInt128> _lastViews;

    /// <param name="shape">The key's column, a list of text, binary or numbers (<see cref="ColumnShape.ListElement"/>).</param>
    /// <param name="account">The lane's account the tables grow from, under its query's memory; null for tables nothing counts.</param>
    internal ListKeys(ColumnShape shape, TableArrays? account = null)
    {
        _shape = shape;
        VortexType element = shape.ListElement ?? throw new ArgumentException($"'{shape.Path}' is not a list a key groups by.", nameof(shape));
        _numbers = element.Kind == VortexTypeKind.Primitive;
        _float = _numbers && element.PrimitiveType.IsFloat();
        _signed = _numbers && element.PrimitiveType.IsSignedInteger();
        _width = _numbers ? element.PrimitiveType.ByteWidth() : 0;
        _account = account ?? TableArrays.Uncounted;
        _table = new ByteKeyTable(account);
        _elements = new ByteKeyTable(account);
    }

    internal override bool Assign(CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, ReadOnlySpan<ulong> selection, Block<int> rowGroups, GroupRanges ranges)
    {
        int node = nodes[0];
        Saw(EncodedForms.EncodingOf(arena, node));
        PrefixList list = new PrefixList(arena, node);
        Meet();
        try
        {
            Assign(in list, new RowCursor(selection, 0, rows), rowGroups);
        }
        finally
        {
            Leave();
        }

        return false;
    }

    /// <summary>The group of each row <paramref name="selected"/> names, its elements numbered first.</summary>
    private void Assign(in PrefixList list, RowCursor selected, Block<int> rowGroups)
    {
        // The row before's elements in this batch, whose views this row's are compared with: the views of another batch
        // name other buffers.
        int lastCount = 0;
        int lastGroup = -1;
        while (selected.Next(out int row))
        {
            if (!list.IsValid(row))
            {
                rowGroups[row] = NullGroup();
                continue;
            }

            (int start, int count) = list.Range(row);
            Scratch.Grow(ref _current, Math.Max(1, count));
            Scratch.Grow(ref _currentViews, Math.Max(1, count));
            Span<int> numbers = _current.AsSpan(0, count);
            Span<UInt128> views = _currentViews.AsSpan(0, count);
            ReadOnlySpan<int> lastNumbers = _last.AsSpan(0, lastCount);
            ReadOnlySpan<UInt128> lastViews = _lastViews.AsSpan(0, lastCount);
            for (int i = 0; i < count; i++)
            {
                if (!list.IsElementValid(start + i))
                {
                    numbers[i] = NullElement;
                    views[i] = default;
                    continue;
                }

                // A stack shares its root's frames with the stack before, and a path its first elements: an element whose
                // view is the one the row before held at the same place, from the end or from the start, is its element.
                UInt128 view = views[i] = list.Identity(start + i);
                int back = lastCount - count + i;
                numbers[i] = (uint)back < (uint)lastCount && lastNumbers[back] >= 0 && lastViews[back] == view ? lastNumbers[back]
                    : i < lastCount && lastNumbers[i] >= 0 && lastViews[i] == view ? lastNumbers[i]
                    : NumberOf(in list, start + i, view);
            }

            if (count != lastCount || lastGroup < 0 || !numbers.SequenceEqual(lastNumbers))
            {
                lastGroup = Lookup(numbers, HashOf(numbers));
            }

            (_current, _last) = (_last, _current);
            (_currentViews, _lastViews) = (_lastViews, _currentViews);
            lastCount = count;
            rowGroups[row] = lastGroup;
        }
    }

    internal override GroupKeys Fresh() => new ListKeys(_shape);

    internal override GroupKeys ForPart(TableArrays? account = null) => new ListKeys(_shape, account);

    internal override long Footprint =>
        _table.Footprint + _elements.Footprint + ((long)(_groupHashes.Length + _elementHashes.Length) * sizeof(ulong))
        + ((long)_seenViews.Length * 16) + ((long)_seenNumbers.Length * sizeof(int)) + ((long)(_current.Length + _last.Length) * sizeof(int))
        + ((long)(_currentViews.Length + _lastViews.Length) * 16);

    /// <summary>The tables' pages and arrays back to the account, and the rows' numbers back to the pool.</summary>
    internal override void Release()
    {
        _table.Release();
        _elements.Release();
        _account.Return(_groupHashes);
        _account.Return(_elementHashes);
        _account.Return(_seenViews);
        _account.Return(_seenNumbers);
        _groupHashes = default;
        _elementHashes = default;
        _seenViews = default;
        _seenNumbers = default;
        _null = -1;
        Count = 0;
        Scratch.Return(ref _current);
        Scratch.Return(ref _last);
        Scratch.Return(ref _currentViews);
        Scratch.Return(ref _lastViews);
        ReleaseCodes();
    }

    internal override int NullNumber => _null;

    internal override bool Orders(int component) => true;

    internal override int CompareKeys(int a, int b, int component) => Compare(this, a, b);

    internal override int CompareKeys(GroupKeys other, int a, int b, int component) => Compare((ListKeys)other, a, b);

    internal override void Keep(ReadOnlySpan<int> groups)
    {
        // The kept groups ascend, and are the entries the table keeps, the null group's with them; their hashes follow.
        int nullGroup = groups.IndexOf(_null);
        _table.Retain(groups);
        for (int i = 0; i < groups.Length; i++)
        {
            _groupHashes[i] = _groupHashes[groups[i]];
        }

        _null = _null < 0 ? -1 : nullGroup;
        Count = groups.Length;
        Renumbered();
    }

    internal override void MergeInto(GroupKeys target, ReadOnlySpan<int> groups, Span<int> map)
    {
        ListKeys into = (ListKeys)target;
        ScratchBlock<int> translated = default;
        try
        {
            for (int i = 0; i < groups.Length; i++)
            {
                int g = groups[i];
                map[i] = g == _null ? into.NullGroup() : into.Lookup(Translated(g, into, ref translated), _groupHashes[g]);
            }
        }
        finally
        {
            Scratch.Return(ref translated);
        }

        MergeSeen(target);
    }

    internal override void Parts(ulong seed, int shift, Span<byte> parts)
    {
        for (int g = 0; g < Count; g++)
        {
            parts[g] = g == _null ? (byte)0 : (byte)((seed == MergeHash.Seed ? _groupHashes[g] : HashUnder(g, seed)) >> shift);
        }
    }

    internal override bool Spills => true;

    internal override GroupKeys ForSpill(TableArrays? account) => new ListKeys(_shape, account);

    internal override long GrowthFor(int more) => _table.GrowthFor(more) + ((long)more * sizeof(ulong));

    internal override void Hashes(ReadOnlySpan<int> groups, Span<ulong> hashes)
    {
        for (int i = 0; i < groups.Length; i++)
        {
            hashes[i] = groups[i] == _null ? 0 : _groupHashes[groups[i]];
        }
    }

    /// <summary>
    /// The null group's place among <paramref name="groups"/>, -1 for none, then each other key's hash, its elements' count
    /// and each element: -1 for a null, or its bytes.
    /// </summary>
    internal override void WriteKeys(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        buffer.Write(_null < 0 ? -1 : groups.IndexOf(_null));
        foreach (int group in groups)
        {
            if (group == _null)
            {
                continue;
            }

            ReadOnlySpan<int> numbers = NumbersOf(group);
            buffer.Write(_groupHashes[group]);
            buffer.Write(numbers.Length);
            foreach (int number in numbers)
            {
                buffer.Write(number < 0 ? -1 : 1);
                if (number >= 0)
                {
                    buffer.WriteBytes(_elements.KeyOf(number));
                }
            }
        }
    }

    internal override void ReadKeys(ref SpillReader reader, Span<int> groups)
    {
        int nullAt = reader.Read<int>();
        ScratchBlock<int> numbers = default;
        try
        {
            for (int i = 0; i < groups.Length; i++)
            {
                if (i == nullAt)
                {
                    groups[i] = NullGroup();
                    continue;
                }

                ulong hash = reader.Read<ulong>();
                int count = reader.Read<int>();
                Scratch.Grow(ref numbers, Math.Max(1, count));
                for (int e = 0; e < count; e++)
                {
                    if (reader.Read<int>() < 0)
                    {
                        numbers[e] = NullElement;
                        continue;
                    }

                    ReadOnlySpan<byte> bytes = reader.Bytes();
                    numbers[e] = Element(bytes, MergeHash.Of(bytes, MergeHash.Seed));
                }

                groups[i] = Lookup(numbers.AsSpan(0, count), hash);
            }
        }
        finally
        {
            Scratch.Return(ref numbers);
        }
    }

    /// <summary>A list is not read as a value, whatever the result holds it: its keys go to a list column (<see cref="Append"/>), read through a record.</summary>
    internal override Func<int, T> Reader<T>(int component) =>
        throw new NotSupportedException($"A key of '{_shape.Path}', a list, is not read as {typeof(T).Name}; read it through a record, As<TRecord>().");

    internal override void Append(int component, ColumnStore store, ReadOnlySpan<int> groups)
    {
        ListStore lists = (ListStore)store;
        ColumnStore elements = lists.Elements;
        Span<byte> number = stackalloc byte[sizeof(ulong)];
        foreach (int group in groups)
        {
            if (group == _null)
            {
                KeyStores.AppendNull(store);
                continue;
            }

            lists.BeginList();
            foreach (int element in NumbersOf(group))
            {
                if (element < 0)
                {
                    KeyStores.AppendNull(elements);
                }
                else if (!_numbers)
                {
                    // The elements came from the column the reader checked as it decoded it: their text is valid.
                    ((VarBinStore)elements).AppendValidated(_elements.KeyOf(element));
                }
                else
                {
                    Value(_elements.KeyOf(element), number);
                    ((FixedStore)elements).AppendBytes(number[.._width]);
                }
            }

            lists.EndList();
        }
    }

    /// <summary>The group of the null list, numbered as it first comes.</summary>
    internal int NullGroup()
    {
        if (_null < 0)
        {
            _null = _table.AddDetached();
            Count = _table.Count;
            HashAt(_null, 0);
        }

        return _null;
    }

    /// <summary>The numbers of group <paramref name="group"/>'s elements, -1 for a null.</summary>
    private ReadOnlySpan<int> NumbersOf(int group) => MemoryMarshal.Cast<byte, int>(_table.KeyOf(group));

    /// <summary>The group of the list of <paramref name="numbers"/>, whose hash is <paramref name="hash"/>, numbered as it first comes.</summary>
    private int Lookup(ReadOnlySpan<int> numbers, ulong hash)
    {
        int group = _table.GetOrAdd(MemoryMarshal.AsBytes(numbers), hash, out bool added);
        if (added)
        {
            Count = _table.Count;
            HashAt(group, hash);
        }

        return group;
    }

    /// <summary>Holds <paramref name="hash"/> as group <paramref name="group"/>'s.</summary>
    private void HashAt(int group, ulong hash)
    {
        if (group >= _groupHashes.Length)
        {
            TableArrays.Resize(_account, ref _groupHashes, Doubled(Math.Max(group + 1, _groupHashes.Length)));
        }

        _groupHashes[group] = hash;
    }

    /// <summary>A list's hash, folded from its elements' bytes' hashes and its length: the same in every lane.</summary>
    private ulong HashOf(ReadOnlySpan<int> numbers)
    {
        ulong hash = 0;
        foreach (int number in numbers)
        {
            hash = Fold(hash, number < 0 ? NullHash : _elementHashes[number]);
        }

        return MergeHash.Of(hash, (ulong)numbers.Length, MergeHash.Seed);
    }

    /// <summary>Group <paramref name="group"/>'s hash under <paramref name="seed"/>, as <see cref="HashOf"/> folds one under <see cref="MergeHash.Seed"/>.</summary>
    private ulong HashUnder(int group, ulong seed)
    {
        ReadOnlySpan<int> numbers = NumbersOf(group);
        ulong hash = 0;
        foreach (int number in numbers)
        {
            hash = Fold(hash, number < 0 ? NullHash : MergeHash.Of(_elements.KeyOf(number), seed));
        }

        return MergeHash.Of(hash, (ulong)numbers.Length, seed);
    }

    /// <summary>
    /// One element's hash folded into its list's: a rotation, so that the order counts, and a product. The elements' hashes are
    /// mixed already, and the list's is mixed once at its end, where two mixes an element took a fifth of a stack key's time.
    /// </summary>
    private static ulong Fold(ulong hash, ulong element) => (System.Numerics.BitOperations.RotateLeft(hash, 23) ^ element) * 0x9E3779B97F4A7C15;

    /// <summary>Group <paramref name="group"/>'s numbers as <paramref name="into"/> numbers its elements, into <paramref name="scratch"/>.</summary>
    private ReadOnlySpan<int> Translated(int group, ListKeys into, ref ScratchBlock<int> scratch)
    {
        ReadOnlySpan<int> numbers = NumbersOf(group);
        Scratch.Grow(ref scratch, Math.Max(1, numbers.Length));
        Span<int> translated = scratch.AsSpan(0, numbers.Length);
        for (int e = 0; e < numbers.Length; e++)
        {
            int number = numbers[e];
            translated[e] = number < 0 ? NullElement : into.Element(_elements.KeyOf(number), _elementHashes[number]);
        }

        return translated;
    }

    /// <summary>The number of element <paramref name="element"/> of the batch, whose view is <paramref name="view"/>, found by it, or by its bytes the first time the batch meets it.</summary>
    private int NumberOf(in PrefixList list, int element, UInt128 view)
    {
        int mask = _seenNumbers.Length - 1;
        ulong mixed = ((ulong)view * 0x9E3779B97F4A7C15) ^ ((ulong)(view >> 64) * 0xC2B2AE3D27D4EB4F);
        int at = (int)(mixed >> 40) & mask;
        while (_seenNumbers[at] != 0)
        {
            if (_seenViews[at] == view)
            {
                return _seenNumbers[at] - 1;
            }

            at = (at + 1) & mask;
        }

        int number;
        if (_numbers)
        {
            Span<byte> ordered = stackalloc byte[sizeof(ulong)];
            list.Element(element, out ReadOnlySpan<byte> value);
            Ordered(value, ordered);
            number = Element(ordered[.._width], MergeHash.Of(ordered[.._width], MergeHash.Seed));
        }
        else
        {
            list.Element(element, out ReadOnlySpan<byte> bytes);
            number = Element(bytes, MergeHash.Of(bytes, MergeHash.Seed));
        }

        // Half full at most: past that, the batch's other elements are found by their bytes.
        if (_seen < _seenNumbers.Length / 2)
        {
            _seenViews[at] = view;
            _seenNumbers[at] = number + 1;
            _seen++;
        }

        return number;
    }

    /// <summary>The number of the element of <paramref name="bytes"/>, whose hash is <paramref name="hash"/>, numbered as it first comes.</summary>
    private int Element(ReadOnlySpan<byte> bytes, ulong hash)
    {
        int number = _elements.GetOrAdd(bytes, hash, out bool added);
        if (added)
        {
            if (number >= _elementHashes.Length)
            {
                TableArrays.Resize(_account, ref _elementHashes, Doubled(Math.Max(number + 1, _elementHashes.Length)));
            }

            _elementHashes[number] = hash;
        }

        return number;
    }

    /// <summary>
    /// A table of the views the batch meets, empty: the views of the batch before name other buffers. It lives as long as
    /// the batch, so that keys kept past their lane's pass, the parts a key of several columns lends its merge, hold none.
    /// </summary>
    private void Meet()
    {
        _seenViews = _account.Rent<UInt128>(MostSeen, zeroed: false);
        _seenNumbers = _account.Rent<int>(MostSeen, zeroed: true);
        _seen = 0;
    }

    /// <summary>The batch's table of views back to the account, the batch done.</summary>
    private void Leave()
    {
        _account.Return(_seenViews);
        _account.Return(_seenNumbers);
        _seenViews = default;
        _seenNumbers = default;
    }

    /// <summary>Two groups by their lists, element by element, each by its bytes, a value before a null and a list before the lists it starts, the null list last.</summary>
    private int Compare(ListKeys right, int a, int b)
    {
        bool leftNull = a == _null;
        bool rightNull = b == right._null;
        if (leftNull || rightNull)
        {
            return leftNull == rightNull ? 0 : leftNull ? 1 : -1;
        }

        ReadOnlySpan<int> left = NumbersOf(a);
        ReadOnlySpan<int> others = right.NumbersOf(b);
        bool shared = ReferenceEquals(this, right);
        for (int e = 0; e < Math.Min(left.Length, others.Length); e++)
        {
            int x = left[e];
            int y = others[e];
            if (x < 0 || y < 0)
            {
                if (x < 0 && y < 0)
                {
                    continue;
                }

                return x < 0 ? 1 : -1;
            }

            if (shared && x == y)
            {
                continue;
            }

            int order = _elements.KeyOf(x).SequenceCompareTo(right._elements.KeyOf(y));
            if (order != 0)
            {
                return Math.Sign(order);
            }
        }

        return left.Length.CompareTo(others.Length);
    }

    /// <summary>A number, little-endian at its width, written big-endian in the order of its value into <paramref name="into"/>.</summary>
    private void Ordered(ReadOnlySpan<byte> value, Span<byte> into)
    {
        ulong bits = _width switch
        {
            1 => value[0],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(value),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(value),
            _ => BinaryPrimitives.ReadUInt64LittleEndian(value),
        };

        ulong sign = 1UL << ((_width * 8) - 1);
        ulong mask = _width == sizeof(ulong) ? ulong.MaxValue : (1UL << (_width * 8)) - 1;
        if (_float)
        {
            bits = Normal(bits);
            bits = (bits & sign) != 0 ? ~bits & mask : bits | sign;
        }
        else if (_signed)
        {
            bits ^= sign;
        }

        for (int b = 0; b < _width; b++)
        {
            into[b] = (byte)(bits >> ((_width - 1 - b) * 8));
        }
    }

    /// <summary>A number written by <see cref="Ordered"/> back to its value, little-endian into <paramref name="into"/>.</summary>
    private void Value(ReadOnlySpan<byte> ordered, Span<byte> into)
    {
        ulong bits = 0;
        for (int b = 0; b < _width; b++)
        {
            bits = (bits << 8) | ordered[b];
        }

        ulong sign = 1UL << ((_width * 8) - 1);
        ulong mask = _width == sizeof(ulong) ? ulong.MaxValue : (1UL << (_width * 8)) - 1;
        if (_float)
        {
            bits = (bits & sign) != 0 ? bits & ~sign : ~bits & mask;
        }
        else if (_signed)
        {
            bits ^= sign;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(into, bits);
    }

    /// <summary>A float's bits as a key holds them: either zero as +0, every NaN as the one.</summary>
    private ulong Normal(ulong bits) => _width switch
    {
        2 => BitConverter.HalfToUInt16Bits(FloatKey.Normal(BitConverter.UInt16BitsToHalf((ushort)bits))),
        4 => BitConverter.SingleToUInt32Bits(FloatKey.Normal(BitConverter.UInt32BitsToSingle((uint)bits))),
        _ => BitConverter.DoubleToUInt64Bits(FloatKey.Normal(BitConverter.UInt64BitsToDouble(bits))),
    };
}
