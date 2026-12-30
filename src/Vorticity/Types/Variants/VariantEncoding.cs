using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.Types.Variants;

/// <summary>
/// Builds values of the Parquet Variant encoding: a metadata of one sorted dictionary of every key
/// the value's objects use, and the value with its objects' fields in their keys' order, ids,
/// offsets and counts each in the fewest bytes that hold them.
/// </summary>
/// <remarks>
/// What <see cref="Variant"/>'s factories build. An object or an array of variants of their own
/// metadata is written again under one dictionary, its values rewritten with the new ids: a
/// convenience for values a caller assembles, not a path rows take in bulk.
/// </remarks>
internal static class VariantEncoding
{
    /// <summary>The empty dictionary of a value that names no key.</summary>
    internal static readonly byte[] EmptyMetadata = [0x01, 0x00, 0x00];

    /// <summary>The variant null.</summary>
    internal static readonly byte[] NullValue = [0x00];

    /// <summary>The order the standard sorts keys in: the unsigned order of their UTF-8 bytes.</summary>
    internal static readonly Comparer<byte[]> KeyOrder = Comparer<byte[]>.Create(static (a, b) => a.AsSpan().SequenceCompareTo(b));

    /// <summary>A primitive of type <paramref name="typeId"/> and <paramref name="payload"/>.</summary>
    internal static byte[] Primitive(int typeId, ReadOnlySpan<byte> payload)
    {
        byte[] value = new byte[1 + payload.Length];
        value[0] = ParquetVariant.Primitive(typeId);
        payload.CopyTo(value.AsSpan(1));
        return value;
    }

    internal static byte[] Bool(bool value) => [ParquetVariant.Primitive(value ? 1 : 2)];

    /// <summary>An integer in the narrowest of the four widths that holds it.</summary>
    internal static byte[] Integer(long value)
    {
        Span<byte> written = stackalloc byte[9];
        return written[..PutInteger(written, value)].ToArray();
    }

    /// <summary><see cref="Integer"/>'s bytes written into <paramref name="into"/>, nine at most. The bytes written.</summary>
    internal static int PutInteger(Span<byte> into, long value)
    {
        if (value is >= sbyte.MinValue and <= sbyte.MaxValue)
        {
            into[0] = ParquetVariant.Primitive(3);
            into[1] = (byte)(sbyte)value;
            return 2;
        }

        if (value is >= short.MinValue and <= short.MaxValue)
        {
            into[0] = ParquetVariant.Primitive(4);
            BinaryPrimitives.WriteInt16LittleEndian(into[1..], (short)value);
            return 3;
        }

        if (value is >= int.MinValue and <= int.MaxValue)
        {
            into[0] = ParquetVariant.Primitive(5);
            BinaryPrimitives.WriteInt32LittleEndian(into[1..], (int)value);
            return 5;
        }

        into[0] = ParquetVariant.Primitive(6);
        BinaryPrimitives.WriteInt64LittleEndian(into[1..], value);
        return 9;
    }

    internal static byte[] Double(double value)
    {
        Span<byte> payload = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(payload, value);
        return Primitive(7, payload);
    }

    internal static byte[] Float(float value)
    {
        Span<byte> payload = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(payload, value);
        return Primitive(14, payload);
    }

    /// <summary>A decimal of <paramref name="scale"/> in the narrowest of its three widths that holds its unscaled value.</summary>
    internal static byte[] Decimal(Int128 unscaled, byte scale)
    {
        Span<byte> written = stackalloc byte[18];
        return written[..PutDecimal(written, unscaled, scale)].ToArray();
    }

    /// <summary><see cref="Decimal"/>'s bytes written into <paramref name="into"/>, eighteen at most. The bytes written.</summary>
    internal static int PutDecimal(Span<byte> into, Int128 unscaled, byte scale)
    {
        into[1] = scale;
        if (unscaled >= int.MinValue && unscaled <= int.MaxValue)
        {
            into[0] = ParquetVariant.Primitive(8);
            BinaryPrimitives.WriteInt32LittleEndian(into[2..], (int)unscaled);
            return 6;
        }

        if (unscaled >= long.MinValue && unscaled <= long.MaxValue)
        {
            into[0] = ParquetVariant.Primitive(9);
            BinaryPrimitives.WriteInt64LittleEndian(into[2..], (long)unscaled);
            return 10;
        }

        into[0] = ParquetVariant.Primitive(10);
        BinaryPrimitives.WriteInt128LittleEndian(into[2..], unscaled);
        return 18;
    }

    internal static byte[] Date(int days)
    {
        Span<byte> payload = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, days);
        return Primitive(11, payload);
    }

    /// <summary>A timestamp of microseconds, adjusted to UTC or local.</summary>
    internal static byte[] Timestamp(long microseconds, bool utc)
    {
        Span<byte> payload = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(payload, microseconds);
        return Primitive(utc ? 12 : 13, payload);
    }

    internal static byte[] Time(long microseconds)
    {
        Span<byte> payload = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(payload, microseconds);
        return Primitive(17, payload);
    }

    internal static byte[] Uuid(Guid value)
    {
        Span<byte> payload = stackalloc byte[16];
        _ = value.TryWriteBytes(payload, bigEndian: true, out _);
        return Primitive(20, payload);
    }

    /// <summary>A string, in the short form when it fits in the header's six bits.</summary>
    internal static byte[] String(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length <= ParquetVariant.MaxShortString)
        {
            byte[] shortValue = new byte[1 + utf8.Length];
            shortValue[0] = (byte)((utf8.Length << 2) | ParquetVariant.BasicShortString);
            utf8.CopyTo(shortValue.AsSpan(1));
            return shortValue;
        }

        return Sized(16, utf8);
    }

    internal static byte[] Binary(ReadOnlySpan<byte> bytes) => Sized(15, bytes);

    private static byte[] Sized(int typeId, ReadOnlySpan<byte> bytes)
    {
        byte[] value = new byte[5 + bytes.Length];
        value[0] = ParquetVariant.Primitive(typeId);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(1), (uint)bytes.Length);
        bytes.CopyTo(value.AsSpan(5));
        return value;
    }

    /// <summary>The metadata of the dictionary <paramref name="keys"/>, sorted and unique.</summary>
    internal static byte[] Metadata(IReadOnlyList<byte[]> keys)
    {
        if (keys.Count == 0)
        {
            return EmptyMetadata;
        }

        int bytes = 0;
        foreach (byte[] key in keys)
        {
            bytes = checked(bytes + key.Length);
        }

        int width = ParquetVariant.WidthOf((uint)Math.Max(bytes, keys.Count));
        byte[] metadata = new byte[1 + width + ((keys.Count + 1) * width) + bytes];

        // Version 1, the strings sorted and unique, the offsets' width.
        metadata[0] = (byte)(0x01 | 0x10 | ((width - 1) << 6));
        int at = 1;
        ParquetVariant.Put(metadata, ref at, (uint)keys.Count, width);
        int offset = 0;
        foreach (byte[] key in keys)
        {
            ParquetVariant.Put(metadata, ref at, (uint)offset, width);
            offset += key.Length;
        }

        ParquetVariant.Put(metadata, ref at, (uint)offset, width);
        foreach (byte[] key in keys)
        {
            key.CopyTo(metadata, at);
            at += key.Length;
        }

        return metadata;
    }

    /// <summary>An object of <paramref name="fields"/>, in their keys' order, under ids of one dictionary.</summary>
    /// <param name="fields">Each field's id and value, sorted by key.</param>
    internal static byte[] Object(IReadOnlyList<(int Id, byte[] Value)> fields)
    {
        int count = fields.Count;
        int maxId = 0;
        int size = 0;
        foreach ((int id, byte[] value) in fields)
        {
            maxId = Math.Max(maxId, id);
            size = checked(size + value.Length);
        }

        int countWidth = count > 0xFF ? 4 : 1;
        int idWidth = ParquetVariant.WidthOf((uint)maxId);
        int offsetWidth = ParquetVariant.WidthOf((uint)size);
        byte[] result = new byte[checked(1 + countWidth + (count * idWidth) + ((count + 1) * offsetWidth) + size)];
        result[0] = (byte)(((((countWidth == 4 ? 1 : 0) << 4) | ((idWidth - 1) << 2) | (offsetWidth - 1)) << 2) | ParquetVariant.BasicObject);
        int at = 1;
        ParquetVariant.Put(result, ref at, (uint)count, countWidth);
        foreach ((int id, _) in fields)
        {
            ParquetVariant.Put(result, ref at, (uint)id, idWidth);
        }

        int offset = 0;
        foreach ((_, byte[] value) in fields)
        {
            ParquetVariant.Put(result, ref at, (uint)offset, offsetWidth);
            offset += value.Length;
        }

        ParquetVariant.Put(result, ref at, (uint)offset, offsetWidth);
        foreach ((_, byte[] value) in fields)
        {
            value.CopyTo(result, at);
            at += value.Length;
        }

        return result;
    }

    /// <summary>An array of <paramref name="elements"/>.</summary>
    internal static byte[] Array(IReadOnlyList<byte[]> elements)
    {
        int count = elements.Count;
        int size = 0;
        foreach (byte[] element in elements)
        {
            size = checked(size + element.Length);
        }

        int countWidth = count > 0xFF ? 4 : 1;
        int offsetWidth = ParquetVariant.WidthOf((uint)size);
        byte[] result = new byte[checked(1 + countWidth + ((count + 1) * offsetWidth) + size)];
        result[0] = (byte)(((((countWidth == 4 ? 1 : 0) << 2) | (offsetWidth - 1)) << 2) | ParquetVariant.BasicArray);
        int at = 1;
        ParquetVariant.Put(result, ref at, (uint)count, countWidth);
        int offset = 0;
        foreach (byte[] element in elements)
        {
            ParquetVariant.Put(result, ref at, (uint)offset, offsetWidth);
            offset += element.Length;
        }

        ParquetVariant.Put(result, ref at, (uint)offset, offsetWidth);
        foreach (byte[] element in elements)
        {
            element.CopyTo(result, at);
            at += element.Length;
        }

        return result;
    }

    /// <summary>
    /// Counts one node of a value being walked against <paramref name="visits"/>, the nodes it may still hold, one a byte
    /// of it: a node takes a byte of its own at least, so a value whose fields name the same bytes over and over, which
    /// would unfold into exponentially many nodes, runs out.
    /// </summary>
    /// <exception cref="VortexFormatException">The value holds more nodes than bytes.</exception>
    internal static void Visit(ref int visits)
    {
        if (--visits < 0)
        {
            throw new VortexFormatException("A variant value names more nodes than its bytes hold: its fields share their bytes.");
        }
    }

    /// <summary>Holds a walk at <paramref name="depth"/> to the nesting a value may have, and counts the node it comes to.</summary>
    private static void Enter(ref int visits, int depth)
    {
        VortexLimits.CheckDepth(depth, VortexLimits.MaxArrayDepth, "Variant");
        Visit(ref visits);
    }

    /// <summary>
    /// Adds every key the objects of <paramref name="value"/> use to <paramref name="keys"/>, a set of <see cref="ByteKeys"/>:
    /// a key already there found by its bytes, and copied only where it is new. <see cref="SortedKeys"/> gives them in
    /// order, once all are in: a value read from a file may name its keys in any order, and as many as its bytes hold.
    /// </summary>
    internal static void CollectKeys(ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> value, HashSet<byte[]> keys)
    {
        int visits = value.Length;
        CollectKeys(metadata, value, keys.GetAlternateLookup<ReadOnlySpan<byte>>(), ref visits, depth: 1);
    }

    /// <summary>Adds <paramref name="key"/> to the set <paramref name="keys"/>, a copy of it, where it is not there yet.</summary>
    internal static void AddKey(HashSet<byte[]> keys, ReadOnlySpan<byte> key) => keys.GetAlternateLookup<ReadOnlySpan<byte>>().Add(key);

    /// <summary>The keys of the set <paramref name="keys"/>, sorted by their bytes, as <see cref="FindKey"/> looks them up.</summary>
    internal static List<byte[]> SortedKeys(HashSet<byte[]> keys)
    {
        List<byte[]> sorted = [.. keys];
        sorted.Sort(KeyOrder);
        return sorted;
    }

    private static void CollectKeys(ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> value, HashSet<byte[]>.AlternateLookup<ReadOnlySpan<byte>> keys, ref int visits, int depth)
    {
        Enter(ref visits, depth);
        VariantKind kind = VariantScalar.KindOf(value);
        if (kind is not (VariantKind.Object or VariantKind.Array))
        {
            return;
        }

        VariantNested nested = VariantNested.Read(value);
        VariantDictionary dictionary = kind == VariantKind.Object ? VariantDictionary.Read(metadata) : default;
        for (int i = 0; i < nested.Count; i++)
        {
            if (kind == VariantKind.Object)
            {
                keys.Add(dictionary[nested.IdAt(i)]);
            }

            CollectKeys(metadata, nested.ValueAt(i), keys, ref visits, depth + 1);
        }
    }

    /// <summary>The index of <paramref name="key"/> in the sorted <paramref name="keys"/>, or its complement where it would go.</summary>
    internal static int FindKey(List<byte[]> keys, ReadOnlySpan<byte> key)
    {
        int low = 0;
        int high = keys.Count - 1;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            int order = keys[middle].AsSpan().SequenceCompareTo(key);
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

        return ~low;
    }

    /// <summary>
    /// Variant values written again under one dictionary, into one buffer of the pool: each node appended once its
    /// children are, as its header and their bytes copied after it, and named by where it lies, so that a composition
    /// makes an array for its whole value alone, where it made one, and a list, for every node.
    /// </summary>
    internal ref struct Composer
    {
        private byte[] _buffer;
        private int _length;

        internal Composer(int capacity) => _buffer = VortexBytePool.Instance.Rent(Math.Max(capacity, 256));

        /// <summary>The bytes of a node written.</summary>
        internal readonly ReadOnlySpan<byte> Bytes((int Start, int Length) node) => _buffer.AsSpan(node.Start, node.Length);

        /// <summary>Gives the buffer back.</summary>
        public void Dispose()
        {
            VortexBytePool.Instance.Return(_buffer);
            _buffer = [];
        }

        /// <summary>
        /// <paramref name="value"/>, read under <paramref name="metadata"/>, written again under the dictionary
        /// <paramref name="keys"/>, which holds every key it uses; where it lies.
        /// </summary>
        internal (int Start, int Length) Rewrite(ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> value, List<byte[]> keys)
        {
            int visits = value.Length;
            return Rewrite(metadata, value, keys, ref visits, depth: 1);
        }

        private (int Start, int Length) Rewrite(ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> value, List<byte[]> keys, ref int visits, int depth)
        {
            Enter(ref visits, depth);
            VariantKind kind = VariantScalar.KindOf(value);
            if (kind is not (VariantKind.Object or VariantKind.Array))
            {
                ReadOnlySpan<byte> scalar = value[..ParquetVariant.SizeOf(value)];
                int start = _length;
                scalar.CopyTo(Append(scalar.Length));
                return (start, scalar.Length);
            }

            VariantNested nested = VariantNested.Read(value);
            int count = nested.Count;
            Block<(int Id, int Start, int Length)> rented = count > 32 ? Blocks.Rent<(int, int, int)>(count) : default;
            Span<(int Id, int Start, int Length)> children = count <= 32 ? stackalloc (int, int, int)[count] : rented.AsSpan()[..count];
            try
            {
                VariantDictionary dictionary = kind == VariantKind.Object ? VariantDictionary.Read(metadata) : default;
                for (int i = 0; i < count; i++)
                {
                    int id = kind == VariantKind.Object ? FindKey(keys, dictionary[nested.IdAt(i)]) : 0;
                    (int start, int length) = Rewrite(metadata, nested.ValueAt(i), keys, ref visits, depth + 1);
                    children[i] = (id, start, length);
                }

                if (kind == VariantKind.Array)
                {
                    return Array(children);
                }

                // The new ids follow the keys' order, which is the order the fields are written in. A value read from a file
                // need not hold its fields in that order, and may hold as many as its bytes do: sorted in n log n, and, where
                // two fields name one key, in the order they came, as each lies after the one before it.
                children.Sort(static (left, right) => left.Id != right.Id ? left.Id.CompareTo(right.Id) : left.Start.CompareTo(right.Start));
                return Object(children);
            }
            finally
            {
                Blocks.Return(rented);
            }
        }

        /// <summary>A node of <paramref name="bytes"/> as they are: a scalar a caller holds.</summary>
        internal (int Start, int Length) Scalar(ReadOnlySpan<byte> bytes)
        {
            int start = _length;
            bytes.CopyTo(Append(bytes.Length));
            return (start, bytes.Length);
        }

        /// <summary>An array of the nodes <paramref name="elements"/>, written, as <see cref="VariantEncoding.Array"/> writes one.</summary>
        internal (int Start, int Length) Array(scoped ReadOnlySpan<(int Id, int Start, int Length)> elements)
        {
            int count = elements.Length;
            int size = 0;
            foreach ((_, _, int length) in elements)
            {
                size = checked(size + length);
            }

            int countWidth = count > 0xFF ? 4 : 1;
            int offsetWidth = ParquetVariant.WidthOf((uint)size);
            int total = checked(1 + countWidth + ((count + 1) * offsetWidth) + size);
            int start = _length;
            Span<byte> result = Append(total);
            result[0] = (byte)(((((countWidth == 4 ? 1 : 0) << 2) | (offsetWidth - 1)) << 2) | ParquetVariant.BasicArray);
            int at = 1;
            ParquetVariant.Put(result, ref at, (uint)count, countWidth);
            int offset = 0;
            foreach ((_, _, int length) in elements)
            {
                ParquetVariant.Put(result, ref at, (uint)offset, offsetWidth);
                offset += length;
            }

            ParquetVariant.Put(result, ref at, (uint)offset, offsetWidth);
            foreach ((_, int from, int length) in elements)
            {
                _buffer.AsSpan(from, length).CopyTo(result[at..]);
                at += length;
            }

            return (start, total);
        }

        /// <summary>An object of the nodes <paramref name="fields"/>, sorted by id, written as <see cref="VariantEncoding.Object"/> writes one.</summary>
        internal (int Start, int Length) Object(scoped ReadOnlySpan<(int Id, int Start, int Length)> fields)
        {
            int count = fields.Length;
            int maxId = 0;
            int size = 0;
            foreach ((int id, _, int length) in fields)
            {
                maxId = Math.Max(maxId, id);
                size = checked(size + length);
            }

            int countWidth = count > 0xFF ? 4 : 1;
            int idWidth = ParquetVariant.WidthOf((uint)maxId);
            int offsetWidth = ParquetVariant.WidthOf((uint)size);
            int total = checked(1 + countWidth + (count * idWidth) + ((count + 1) * offsetWidth) + size);
            int start = _length;
            Span<byte> result = Append(total);
            result[0] = (byte)(((((countWidth == 4 ? 1 : 0) << 4) | ((idWidth - 1) << 2) | (offsetWidth - 1)) << 2) | ParquetVariant.BasicObject);
            int at = 1;
            ParquetVariant.Put(result, ref at, (uint)count, countWidth);
            foreach ((int id, _, _) in fields)
            {
                ParquetVariant.Put(result, ref at, (uint)id, idWidth);
            }

            int offset = 0;
            foreach ((_, _, int length) in fields)
            {
                ParquetVariant.Put(result, ref at, (uint)offset, offsetWidth);
                offset += length;
            }

            ParquetVariant.Put(result, ref at, (uint)offset, offsetWidth);
            foreach ((_, int from, int length) in fields)
            {
                _buffer.AsSpan(from, length).CopyTo(result[at..]);
                at += length;
            }

            return (start, total);
        }

        /// <summary><paramref name="count"/> bytes at the buffer's end, the buffer grown into a larger one of the pool where it is full.</summary>
        private Span<byte> Append(int count)
        {
            if (_buffer.Length - _length < count)
            {
                byte[] larger = VortexBytePool.Instance.Rent(Math.Max(checked(_length + count), _buffer.Length * 2));
                _buffer.AsSpan(0, _length).CopyTo(larger);
                VortexBytePool.Instance.Return(_buffer);
                _buffer = larger;
            }

            Span<byte> span = _buffer.AsSpan(_length, count);
            _length += count;
            return span;
        }
    }

    /// <summary>The value of key <paramref name="name"/> in the object <paramref name="value"/>, or false when it has no such key.</summary>
    internal static bool TryField(ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> value, ReadOnlySpan<byte> name, out ReadOnlySpan<byte> field)
    {
        field = default;
        if (VariantScalar.KindOf(value) != VariantKind.Object)
        {
            return false;
        }

        VariantDictionary dictionary = VariantDictionary.Read(metadata);
        int id = dictionary.Find(name);
        if (id < 0)
        {
            return false;
        }

        return TryField(VariantNested.Read(value), id, out field);
    }

    /// <summary>The field of id <paramref name="id"/> in <paramref name="nested"/>, an object.</summary>
    internal static bool TryField(VariantNested nested, int id, out ReadOnlySpan<byte> field)
    {
        for (int i = 0; i < nested.Count; i++)
        {
            if (nested.IdAt(i) == id)
            {
                field = nested.ValueAt(i);
                return true;
            }
        }

        field = default;
        return false;
    }

    /// <summary>Element <paramref name="index"/> of the array <paramref name="value"/>, or false when there is none.</summary>
    internal static bool TryElement(ReadOnlySpan<byte> value, int index, out ReadOnlySpan<byte> element)
    {
        element = default;
        if (VariantScalar.KindOf(value) != VariantKind.Array)
        {
            return false;
        }

        VariantNested array = VariantNested.Read(value);
        if ((uint)index >= (uint)array.Count)
        {
            return false;
        }

        element = array.ValueAt(index);
        return true;
    }

    /// <summary>
    /// Whether two values are equal under the encoding's equivalence classes: integers and decimals
    /// by their number, floats and doubles by theirs, an object by its keys and their values
    /// whatever ids name them, an array element by element, anything else by its type and bytes.
    /// </summary>
    internal static bool ValueEquals(ReadOnlySpan<byte> leftMetadata, ReadOnlySpan<byte> left, ReadOnlySpan<byte> rightMetadata, ReadOnlySpan<byte> right)
    {
        int visits = left.Length + right.Length;
        return ValueEquals(leftMetadata, left, rightMetadata, right, ref visits, depth: 1);
    }

    private static bool ValueEquals(
        ReadOnlySpan<byte> leftMetadata, ReadOnlySpan<byte> left, ReadOnlySpan<byte> rightMetadata, ReadOnlySpan<byte> right, ref int visits, int depth)
    {
        Enter(ref visits, depth);
        VariantScalar a = VariantScalar.Read(left);
        VariantScalar b = VariantScalar.Read(right);
        if (IsExact(a.Kind) && IsExact(b.Kind))
        {
            return Normalized(a) == Normalized(b);
        }

        if (a.Kind is VariantKind.Float or VariantKind.Double && b.Kind is VariantKind.Float or VariantKind.Double)
        {
            return a.Number.Equals(b.Number);
        }

        if (a.Kind != b.Kind)
        {
            return false;
        }

        switch (a.Kind)
        {
            case VariantKind.Object:
            {
                VariantNested x = VariantNested.Read(left);
                VariantNested y = VariantNested.Read(right);
                if (x.Count != y.Count)
                {
                    return false;
                }

                VariantDictionary xs = VariantDictionary.Read(leftMetadata);
                VariantDictionary ys = VariantDictionary.Read(rightMetadata);
                for (int i = 0; i < x.Count; i++)
                {
                    // The encoding lists an object's fields in the order of their names, so two objects of the same keys
                    // list them alike: the field at the same place is the one of the same name, and a search, a pass over
                    // the other object's fields, is left to a writer that did not keep that order.
                    ReadOnlySpan<byte> name = xs[x.IdAt(i)];
                    ReadOnlySpan<byte> other;
                    if (ys[y.IdAt(i)].SequenceEqual(name))
                    {
                        other = y.ValueAt(i);
                    }
                    else
                    {
                        int id = ys.Find(name);
                        if (id < 0 || !TryField(y, id, out other))
                        {
                            return false;
                        }
                    }

                    if (!ValueEquals(leftMetadata, x.ValueAt(i), rightMetadata, other, ref visits, depth + 1))
                    {
                        return false;
                    }
                }

                return true;
            }

            case VariantKind.Array:
            {
                VariantNested x = VariantNested.Read(left);
                VariantNested y = VariantNested.Read(right);
                if (x.Count != y.Count)
                {
                    return false;
                }

                for (int i = 0; i < x.Count; i++)
                {
                    if (!ValueEquals(leftMetadata, x.ValueAt(i), rightMetadata, y.ValueAt(i), ref visits, depth + 1))
                    {
                        return false;
                    }
                }

                return true;
            }

            case VariantKind.Timestamp:
            case VariantKind.LocalTimestamp:
                return NanosecondsOf(a) == NanosecondsOf(b);
            default:
                return a.Integer == b.Integer && a.Bytes.SequenceEqual(b.Bytes);
        }
    }

    /// <summary>A hash that equal values under <see cref="ValueEquals(ReadOnlySpan{byte}, ReadOnlySpan{byte}, ReadOnlySpan{byte}, ReadOnlySpan{byte})"/> share.</summary>
    internal static int ValueHash(ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> value)
    {
        int visits = value.Length;
        return ValueHash(metadata, value, ref visits, depth: 1);
    }

    private static int ValueHash(ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> value, ref int visits, int depth)
    {
        Enter(ref visits, depth);
        VariantScalar scalar = VariantScalar.Read(value);
        HashCode hash = default;
        if (IsExact(scalar.Kind))
        {
            (Int128 unscaled, int scale) = Normalized(scalar);
            hash.Add(1);
            hash.Add(unscaled);
            hash.Add(scale);
            return hash.ToHashCode();
        }

        switch (scalar.Kind)
        {
            case VariantKind.Float:
            case VariantKind.Double:
                hash.Add(2);
                hash.Add(scalar.Number);
                return hash.ToHashCode();
            case VariantKind.Object:
            {
                // Order-free: the fields of two equal objects need not lie in the same order of ids.
                VariantNested nested = VariantNested.Read(value);
                VariantDictionary dictionary = VariantDictionary.Read(metadata);
                int sum = 0;
                for (int i = 0; i < nested.Count; i++)
                {
                    HashCode field = default;
                    field.AddBytes(dictionary[nested.IdAt(i)]);
                    field.Add(ValueHash(metadata, nested.ValueAt(i), ref visits, depth + 1));
                    sum = unchecked(sum + field.ToHashCode());
                }

                hash.Add(VariantKind.Object);
                hash.Add(sum);
                return hash.ToHashCode();
            }

            case VariantKind.Array:
            {
                VariantNested nested = VariantNested.Read(value);
                hash.Add(VariantKind.Array);
                for (int i = 0; i < nested.Count; i++)
                {
                    hash.Add(ValueHash(metadata, nested.ValueAt(i), ref visits, depth + 1));
                }

                return hash.ToHashCode();
            }

            case VariantKind.Timestamp:
            case VariantKind.LocalTimestamp:
                hash.Add(scalar.Kind);
                hash.Add(scalar.Microseconds);
                return hash.ToHashCode();
            default:
                hash.Add(scalar.Kind);
                hash.Add(scalar.Integer);
                hash.AddBytes(scalar.Bytes);
                return hash.ToHashCode();
        }
    }

    /// <summary>A timestamp as nanoseconds, whichever unit it counts: the one measure two units compare in.</summary>
    private static Int128 NanosecondsOf(VariantScalar scalar) => scalar.Nanoseconds ? scalar.Integer : scalar.Integer * 1000;

    /// <summary>Whether a kind is of the exact numerics, the integers of every width and the decimals.</summary>
    internal static bool IsExact(VariantKind kind) =>
        kind is VariantKind.Int8 or VariantKind.Int16 or VariantKind.Int32 or VariantKind.Int64 or VariantKind.Decimal;

    /// <summary>An exact number as its unscaled value and scale, trailing zeros taken off.</summary>
    private static (Int128 Unscaled, int Scale) Normalized(VariantScalar scalar)
    {
        Int128 unscaled = scalar.Integer;
        int scale = scalar.Kind == VariantKind.Decimal ? scalar.Scale : 0;
        while (scale > 0 && unscaled % 10 == 0)
        {
            unscaled /= 10;
            scale--;
        }

        return (unscaled, scale);
    }

    /// <summary>
    /// Writes <paramref name="value"/> as JSON: an object's keys in their order, a decimal as the
    /// number it is, a date, a time, a timestamp and a uuid as their ISO text, a binary as base64.
    /// </summary>
    internal static void WriteJson(Utf8JsonWriter json, ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> value)
    {
        int visits = value.Length;
        WriteJson(json, metadata, value, ref visits, depth: 1);
    }

    private static void WriteJson(Utf8JsonWriter json, ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> value, ref int visits, int depth)
    {
        Enter(ref visits, depth);
        VariantScalar scalar = VariantScalar.Read(value);
        switch (scalar.Kind)
        {
            case VariantKind.Null:
                json.WriteNullValue();
                return;
            case VariantKind.Bool:
                json.WriteBooleanValue(scalar.Integer != 0);
                return;
            case VariantKind.Int8:
            case VariantKind.Int16:
            case VariantKind.Int32:
            case VariantKind.Int64:
                json.WriteNumberValue((long)scalar.Integer);
                return;
            case VariantKind.Float:
            case VariantKind.Double:
                if (double.IsFinite(scalar.Number))
                {
                    json.WriteNumberValue(scalar.Number);
                }
                else
                {
                    json.WriteStringValue(scalar.Number.ToString(CultureInfo.InvariantCulture));
                }

                return;
            case VariantKind.Decimal:
                json.WriteRawValue(DecimalText(scalar.Integer, scalar.Scale), skipInputValidation: true);
                return;
            case VariantKind.String:
                json.WriteStringValue(scalar.Bytes);
                return;
            case VariantKind.Binary:
                json.WriteBase64StringValue(scalar.Bytes);
                return;
            case VariantKind.Date:
                // A date past the years ISO text writes is written as its count of days, as it is stored.
                if (TryDate(scalar.Integer, out DateOnly date))
                {
                    json.WriteStringValue(date.ToString("O", CultureInfo.InvariantCulture));
                }
                else
                {
                    json.WriteNumberValue((long)scalar.Integer);
                }

                return;
            case VariantKind.Time:
                if (TryTime(scalar.Integer, out TimeOnly time))
                {
                    json.WriteStringValue(time.ToString("O", CultureInfo.InvariantCulture));
                }
                else
                {
                    json.WriteNumberValue((long)scalar.Integer);
                }

                return;
            case VariantKind.Timestamp:
            case VariantKind.LocalTimestamp:
                // An instant past the years ISO text writes is written as its count of units since 1970, as it is stored.
                if (TimestampText(scalar, utc: scalar.Kind == VariantKind.Timestamp) is { } text)
                {
                    json.WriteStringValue(text);
                }
                else
                {
                    json.WriteNumberValue((long)scalar.Integer);
                }

                return;
            case VariantKind.Uuid:
                json.WriteStringValue(new Guid(scalar.Bytes, bigEndian: true).ToString("D", CultureInfo.InvariantCulture));
                return;
            case VariantKind.Object:
            {
                VariantNested nested = VariantNested.Read(value);
                VariantDictionary dictionary = VariantDictionary.Read(metadata);
                json.WriteStartObject();
                for (int i = 0; i < nested.Count; i++)
                {
                    json.WritePropertyName(dictionary[nested.IdAt(i)]);
                    WriteJson(json, metadata, nested.ValueAt(i), ref visits, depth + 1);
                }

                json.WriteEndObject();
                return;
            }

            default:
            {
                VariantNested nested = VariantNested.Read(value);
                json.WriteStartArray();
                for (int i = 0; i < nested.Count; i++)
                {
                    WriteJson(json, metadata, nested.ValueAt(i), ref visits, depth + 1);
                }

                json.WriteEndArray();
                return;
            }
        }
    }

    /// <summary>The day number of 1970-01-01, which a variant's dates count from.</summary>
    internal const int EpochDay = 719_162;

    /// <summary>The magnitude of <paramref name="value"/>, -2^127's included, which <see cref="Int128.Abs"/> refuses.</summary>
    internal static UInt128 Magnitude(Int128 value) => value < 0 ? (UInt128)(-(value + 1)) + 1 : (UInt128)value;

    /// <summary>The date <paramref name="days"/> from 1970-01-01 name: false past the years 1 to 9999 <see cref="DateOnly"/> holds.</summary>
    internal static bool TryDate(Int128 days, out DateOnly date)
    {
        Int128 number = days + EpochDay;
        bool held = number >= DateOnly.MinValue.DayNumber && number <= DateOnly.MaxValue.DayNumber;
        date = held ? DateOnly.FromDayNumber((int)number) : default;
        return held;
    }

    /// <summary>The time of day <paramref name="microseconds"/> past midnight name: false outside a day.</summary>
    internal static bool TryTime(Int128 microseconds, out TimeOnly time)
    {
        bool held = microseconds >= 0 && microseconds < TimeSpan.TicksPerDay / TimeSpan.TicksPerMicrosecond;
        time = held ? new TimeOnly((long)microseconds * TimeSpan.TicksPerMicrosecond) : default;
        return held;
    }

    /// <summary>A decimal's text: its unscaled digits with the point <paramref name="scale"/> digits from the right.</summary>
    internal static string DecimalText(Int128 unscaled, int scale)
    {
        string digits = Magnitude(unscaled).ToString(CultureInfo.InvariantCulture);
        if (scale > 0)
        {
            digits = digits.PadLeft(scale + 1, '0');
            digits = digits[..^scale] + "." + digits[^scale..];
        }

        return unscaled < 0 ? "-" + digits : digits;
    }

    /// <summary>A timestamp's ISO text; null for an instant past the years 1 to 9999 that <see cref="DateTime"/> holds.</summary>
    private static string? TimestampText(VariantScalar scalar, bool utc)
    {
        long micros = scalar.Microseconds;
        Int128 ticks = (Int128)micros * TimeSpan.TicksPerMicrosecond + DateTime.UnixEpoch.Ticks;
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
        {
            return null;
        }

        DateTime time = new((long)ticks, DateTimeKind.Unspecified);
        string text = time.ToString("yyyy-MM-ddTHH:mm:ss.ffffff", CultureInfo.InvariantCulture);
        if (scalar.Nanoseconds)
        {
            long nanos = (long)(scalar.Integer - ((Int128)micros * 1000));
            text += nanos.ToString("000", CultureInfo.InvariantCulture);
        }

        return utc ? text + "Z" : text;
    }

    /// <summary>The variant a JSON document holds: an integer in the narrowest width that holds it, any other number a double.</summary>
    /// <remarks>
    /// Two passes over the text and no tree. The first gathers every key, sorts them into the dictionary and gives each
    /// occurrence its id; the second writes each value where it ends up, a container's members first and its header put in
    /// front of them once their count and sizes are known, an object's values put in its keys' order then. A tree of nodes
    /// took a list a container, an array a key and a scalar, a set of the keys and a copy of each level into the next:
    /// 7.86 KB and 4.08 us for an object of fifteen members in 400 bytes of JSON.
    /// <para>
    /// The documents of a column mostly name the same keys in the same order. Those of the last two that did are kept with
    /// their dictionary (<see cref="JsonKeys"/>), and a document is first written in the second pass alone, each key held
    /// against the one in its place; at the first that differs, or any fault, it is read again in two.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">The text is not one JSON document of UTF-8, or an object repeats a key.</exception>
    internal static (byte[] Metadata, byte[] Value) FromJson(ReadOnlySpan<byte> utf8)
    {
        JsonReaderOptions options = new() { CommentHandling = JsonCommentHandling.Skip };
        JsonWriting writing = new(utf8.Length);
        try
        {
            Utf8JsonReader reader = new(utf8, options);
            if (JsonKeys.Last is { } keys)
            {
                bool same = writing.TryWrite(ref reader, keys);
                JsonKeys.Met(keys, same);
                if (same)
                {
                    return (keys.Metadata, writing.Written.ToArray());
                }

                reader = new Utf8JsonReader(utf8, options);
            }

            byte[] metadata = writing.Dictionary(ref reader);
            reader = new Utf8JsonReader(utf8, options);
            _ = reader.Read();
            _ = writing.Value(ref reader);
            writing.Keep();
            return (metadata, writing.Written.ToArray());
        }
        finally
        {
            writing.Return();
        }
    }

    /// <summary>
    /// The scratch of a JSON document's two passes, blocks of the pool given back whole. A block that grows is seen at its
    /// whole capacity, so its length is the room it has, as an array's is.
    /// </summary>
    private struct JsonWriting
    {
        /// <summary>The value's bytes as far as they are written.</summary>
        private Block<byte> _value;
        private int _length;

        /// <summary>Each key's bytes, in the order the text names them, then each occurrence's place and id.</summary>
        private Block<byte> _keys;
        private Block<Occurrence> _occurrences;
        private Block<int> _ids;

        /// <summary>The occurrence the second pass meets next.</summary>
        private int _next;

        /// <summary>The members of the containers open, the innermost last.</summary>
        private Block<Member> _members;
        private int _open;

        /// <summary>An object's values while they are put in its keys' order.</summary>
        private Block<byte> _moved;

        /// <summary>The dictionary, which names a key an object repeats.</summary>
        private byte[]? _metadata;

        /// <summary>The keys the text is held against, in the pass that makes no dictionary; null in the two others.</summary>
        private JsonKeys? _known;

        /// <summary>The keys the first pass met and their bytes.</summary>
        private int _count;
        private int _keyBytes;

        private readonly int _textBytes;

        internal JsonWriting(int textBytes)
        {
            _textBytes = textBytes;
            _value = Whole<byte>(Math.Max(256, textBytes + 64));
            _members = Whole<Member>(32);
        }

        internal readonly ReadOnlySpan<byte> Written => _value.AsSpan(0, _length);

        /// <summary>
        /// The value written in one pass, the text naming <paramref name="keys"/> and no other; false when it does not, or is
        /// not one document that can be written, which the two passes then tell: nothing is kept of this one.
        /// </summary>
        internal bool TryWrite(ref Utf8JsonReader reader, JsonKeys keys)
        {
            bool written;
            _known = keys;
            _metadata = keys.Metadata;
            try
            {
                written = reader.Read() && Value(ref reader) && _next == keys.Count && !reader.Read();
            }
            catch (Exception fault) when (fault is JsonException or ArgumentException)
            {
                written = false;
            }

            _known = null;
            if (!written)
            {
                _metadata = null;
                _length = 0;
                _next = 0;
                _open = 0;
            }

            return written;
        }

        /// <summary>Keeps the keys of the two passes for the documents to come.</summary>
        internal readonly void Keep()
        {
            if (_count > 0)
            {
                JsonKeys.Keep(_keys.AsSpan(0, _keyBytes), _occurrences.AsSpan(0, _count), _ids.AsSpan(0, _count), _metadata!);
            }
        }

        /// <summary>
        /// The first pass: the text checked to be one document, its keys gathered, sorted and made unique, each
        /// occurrence given its key's id. The metadata of the dictionary.
        /// </summary>
        internal byte[] Dictionary(ref Utf8JsonReader reader)
        {
            int count = 0;
            int bytes = 0;
            _keys = Whole<byte>(Math.Max(16, _textBytes));
            _occurrences = Whole<Occurrence>(32);
            try
            {
                if (!reader.Read())
                {
                    throw new ArgumentException("The JSON text holds no value.", "utf8");
                }

                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    while (reader.Read())
                    {
                        if (reader.TokenType == JsonTokenType.PropertyName)
                        {
                            if (count == _occurrences.Length)
                            {
                                Grow(ref _occurrences, count * 2);
                            }

                            int length = Unescaped(ref reader, _keys.AsSpan(bytes));
                            _occurrences[count] = new Occurrence(bytes, length, count);
                            bytes += length;
                            count++;
                        }
                        else if (reader.CurrentDepth == 0)
                        {
                            // The root's end.
                            break;
                        }
                    }
                }

                if (reader.Read())
                {
                    throw new ArgumentException("The JSON text holds more than one value.", "utf8");
                }
            }
            catch (JsonException malformed)
            {
                throw new ArgumentException($"The text is not JSON: {malformed.Message}", "utf8", malformed);
            }

            _count = count;
            _keyBytes = bytes;
            if (count == 0)
            {
                return _metadata = EmptyMetadata;
            }

            Span<Occurrence> sorted = _occurrences.AsSpan(0, count);
            if (count <= 32)
            {
                // In place, as the runtime's sort does below 16: its comparer, a struct, would be boxed.
                for (int i = 1; i < count; i++)
                {
                    Occurrence moved = sorted[i];
                    int j = i - 1;
                    for (; j >= 0 && Key(sorted[j]).SequenceCompareTo(Key(moved)) > 0; j--)
                    {
                        sorted[j + 1] = sorted[j];
                    }

                    sorted[j + 1] = moved;
                }
            }
            else
            {
                sorted.Sort(new KeyBytes(_keys.Array()));
            }

            _ids = Blocks.Rent<int>(count);
            int unique = 0;
            int uniqueBytes = 0;
            for (int i = 0; i < count; i++)
            {
                if (i == 0 || !Key(sorted[i]).SequenceEqual(Key(sorted[i - 1])))
                {
                    unique++;
                    uniqueBytes += sorted[i].Length;
                }

                _ids[sorted[i].Index] = unique - 1;
            }

            int width = ParquetVariant.WidthOf((uint)Math.Max(uniqueBytes, unique));
            byte[] metadata = new byte[1 + width + ((unique + 1) * width) + uniqueBytes];

            // Version 1, the strings sorted and unique, the offsets' width.
            metadata[0] = (byte)(0x01 | 0x10 | ((width - 1) << 6));
            int at = 1;
            ParquetVariant.Put(metadata, ref at, (uint)unique, width);
            int strings = at + ((unique + 1) * width);
            int offset = 0;
            for (int i = 0; i < count; i++)
            {
                if (i == 0 || _ids[sorted[i].Index] != _ids[sorted[i - 1].Index])
                {
                    ParquetVariant.Put(metadata, ref at, (uint)offset, width);
                    Key(sorted[i]).CopyTo(metadata.AsSpan(strings + offset));
                    offset += sorted[i].Length;
                }
            }

            ParquetVariant.Put(metadata, ref at, (uint)offset, width);
            return _metadata = metadata;
        }

        /// <summary>
        /// The second pass: the value at <paramref name="reader"/>'s token written, and every value it holds; false once a key
        /// is not the one known in its place.
        /// </summary>
        internal bool Value(ref Utf8JsonReader reader)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    return Object(ref reader);
                case JsonTokenType.StartArray:
                    return Array(ref reader);
                case JsonTokenType.String:
                    String(ref reader);
                    break;
                case JsonTokenType.Number:
                    Number(ref reader);
                    break;
                default:
                    Reserve(1);
                    _value[_length++] = reader.TokenType switch
                    {
                        JsonTokenType.True => ParquetVariant.Primitive(1),
                        JsonTokenType.False => ParquetVariant.Primitive(2),
                        _ => NullValue[0],
                    };
                    break;
            }

            return true;
        }

        internal readonly void Return()
        {
            Blocks.Return(_value);
            Blocks.Return(_keys);
            Blocks.Return(_occurrences);
            Blocks.Return(_members);
            Blocks.Return(_ids);
            Blocks.Return(_moved);
        }

        private readonly ReadOnlySpan<byte> Key(Occurrence occurrence) => _keys.AsSpan(occurrence.Start, occurrence.Length);

        /// <summary>An object: its values written in the text's order, then moved behind its header in its keys' order.</summary>
        private bool Object(ref Utf8JsonReader reader)
        {
            int start = _length;
            int first = _open;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                int id = _known is null ? _ids[_next] : _known.IdAt(_next, ref reader);
                if (id < 0)
                {
                    return false;
                }

                _next++;
                _ = reader.Read();
                int at = _length;
                if (!Value(ref reader))
                {
                    return false;
                }

                Open(new Member(id, at, _length - at));
            }

            int count = _open - first;
            Span<Member> members = _members.AsSpan(first, count);
            bool ordered = true;
            int maxId = 0;
            for (int i = 0; i < count; i++)
            {
                maxId = Math.Max(maxId, members[i].Id);
                ordered &= i == 0 || members[i].Id > members[i - 1].Id;
            }

            if (!ordered)
            {
                members.Sort(static (a, b) => a.Id.CompareTo(b.Id));
                for (int i = 1; i < count; i++)
                {
                    if (members[i].Id == members[i - 1].Id)
                    {
                        throw new ArgumentException(
                            $"A JSON object repeats the key '{Encoding.UTF8.GetString(VariantDictionary.Read(_metadata)[members[i].Id])}'.");
                    }
                }
            }

            int size = _length - start;
            int countWidth = count > 0xFF ? 4 : 1;
            int idWidth = ParquetVariant.WidthOf((uint)maxId);
            int offsetWidth = ParquetVariant.WidthOf((uint)size);
            int header = checked(1 + countWidth + (count * idWidth) + ((count + 1) * offsetWidth));
            Reserve(header);
            Span<byte> value = _value;
            if (ordered)
            {
                value.Slice(start, size).CopyTo(value[(start + header)..]);
            }
            else
            {
                if (_moved.Length < size)
                {
                    // Emptied before the rent, which may fail: the owner would give back a second time bytes the pool lends again.
                    Blocks.Return(_moved);
                    _moved = default;
                    _moved = Whole<byte>(size);
                }

                value.Slice(start, size).CopyTo(_moved);
                int to = start + header;
                foreach (Member member in members)
                {
                    _moved.AsSpan(member.Start - start, member.Length).CopyTo(value[to..]);
                    to += member.Length;
                }
            }

            value[start] = (byte)(((((countWidth == 4 ? 1 : 0) << 4) | ((idWidth - 1) << 2) | (offsetWidth - 1)) << 2) | ParquetVariant.BasicObject);
            int put = start + 1;
            ParquetVariant.Put(value, ref put, (uint)count, countWidth);
            foreach (Member member in members)
            {
                ParquetVariant.Put(value, ref put, (uint)member.Id, idWidth);
            }

            int offset = 0;
            foreach (Member member in members)
            {
                ParquetVariant.Put(value, ref put, (uint)offset, offsetWidth);
                offset += member.Length;
            }

            ParquetVariant.Put(value, ref put, (uint)offset, offsetWidth);
            _length += header;
            _open = first;
            return true;
        }

        /// <summary>An array: its elements written in order, then moved behind its header.</summary>
        private bool Array(ref Utf8JsonReader reader)
        {
            int start = _length;
            int first = _open;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                int at = _length;
                if (!Value(ref reader))
                {
                    return false;
                }

                Open(new Member(0, at, _length - at));
            }

            int count = _open - first;
            int size = _length - start;
            int countWidth = count > 0xFF ? 4 : 1;
            int offsetWidth = ParquetVariant.WidthOf((uint)size);
            int header = checked(1 + countWidth + ((count + 1) * offsetWidth));
            Reserve(header);
            Span<byte> value = _value;
            value.Slice(start, size).CopyTo(value[(start + header)..]);
            value[start] = (byte)(((((countWidth == 4 ? 1 : 0) << 2) | (offsetWidth - 1)) << 2) | ParquetVariant.BasicArray);
            int put = start + 1;
            ParquetVariant.Put(value, ref put, (uint)count, countWidth);
            foreach (Member element in _members.AsSpan(first, count))
            {
                ParquetVariant.Put(value, ref put, (uint)(element.Start - start), offsetWidth);
            }

            ParquetVariant.Put(value, ref put, (uint)size, offsetWidth);
            _length += header;
            _open = first;
            return true;
        }

        /// <summary>A string, in the short form when it fits in the header's six bits.</summary>
        private void String(ref Utf8JsonReader reader)
        {
            // The text's bytes bound the string's: an escape only shortens it.
            int most = reader.ValueSpan.Length;
            int header = most <= ParquetVariant.MaxShortString ? 1 : 5;
            Reserve(header + most);
            int length = Unescaped(ref reader, _value.AsSpan(_length + header, most));
            if (length <= ParquetVariant.MaxShortString)
            {
                if (header != 1)
                {
                    _value.AsSpan(_length + header, length).CopyTo(_value.AsSpan(_length + 1));
                }

                _value[_length] = (byte)((length << 2) | ParquetVariant.BasicShortString);
                _length += 1 + length;
                return;
            }

            _value[_length] = ParquetVariant.Primitive(16);
            BinaryPrimitives.WriteUInt32LittleEndian(_value.AsSpan(_length + 1), (uint)length);
            _length += 5 + length;
        }

        /// <summary>
        /// A number: an integer in the narrowest width that holds it, past 64 bits a decimal of scale 0 while 38 digits
        /// hold it, any other a double.
        /// </summary>
        private void Number(ref Utf8JsonReader reader)
        {
            Reserve(18);
            Span<byte> into = _value.AsSpan(_length);
            if (reader.TryGetInt64(out long integer))
            {
                _length += PutInteger(into, integer);
                return;
            }

            ReadOnlySpan<byte> text = reader.ValueSpan;
            if (text.IndexOfAny(".eE"u8) < 0 && text.Length <= 39
                && Int128.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out Int128 wide)
                && Magnitude(wide) < (UInt128)DecimalLimit)
            {
                _length += PutDecimal(into, wide, 0);
                return;
            }

            into[0] = ParquetVariant.Primitive(7);
            BinaryPrimitives.WriteDoubleLittleEndian(into[1..], reader.GetDouble());
            _length += 9;
        }

        /// <summary>Room for <paramref name="bytes"/> more bytes of the value.</summary>
        private void Reserve(int bytes)
        {
            if (_value.Length - _length < bytes)
            {
                Grow(ref _value, Math.Max(_value.Length * 2, _length + bytes));
            }
        }

        private void Open(Member member)
        {
            if (_open == _members.Length)
            {
                Grow(ref _members, _open * 2);
            }

            _members[_open++] = member;
        }

        /// <summary>The string at <paramref name="reader"/> unescaped into <paramref name="into"/>, checked to be UTF-8. Its length.</summary>
        private static int Unescaped(ref Utf8JsonReader reader, Span<byte> into)
        {
            int length;
            if (reader.ValueIsEscaped)
            {
                try
                {
                    length = reader.CopyString(into);
                }
                catch (InvalidOperationException invalid)
                {
                    throw new ArgumentException("The text is not JSON: a string is not UTF-8.", "utf8", invalid);
                }
            }
            else
            {
                reader.ValueSpan.CopyTo(into);
                length = reader.ValueSpan.Length;
            }

            if (!Utf8.IsValid(into[..length]))
            {
                throw new ArgumentException("The text is not JSON: a string is not UTF-8.", "utf8");
            }

            return length;
        }

        /// <summary>A block of <paramref name="length"/> elements at least, seen at its whole capacity.</summary>
        private static Block<T> Whole<T>(int length)
            where T : unmanaged
        {
            Block<T> block = Blocks.Rent<T>(length);
            return block.WithLength(block.Capacity);
        }

        /// <summary><paramref name="block"/> grown to <paramref name="size"/> elements at least, what it held kept, seen at its whole capacity.</summary>
        private static void Grow<T>(ref Block<T> block, int size)
            where T : unmanaged
        {
            Blocks.Grow(ref block, size);
            block = block.WithLength(block.Capacity);
        }
    }

    /// <summary>A key as the text names it: its bytes' place among the keys gathered, and which occurrence it is.</summary>
    private readonly record struct Occurrence(int Start, int Length, int Index);

    /// <summary>
    /// The keys of a JSON document in the order its text names them, with their dictionary and the id of each: those of the
    /// last two documents that named the same, for the next ones, which mostly do. It is never written once made, and any
    /// thread reads it.
    /// </summary>
    private sealed class JsonKeys
    {
        /// <summary>The keys kept at most, and their bytes: a document of more is written in two passes, whatever came before it.</summary>
        private const int MostKeys = 256;
        private const int MostBytes = 4 * 1024;

        /// <summary>The documents in a row that name other keys before these are let go, so that none is read a third time for nothing.</summary>
        private const int MostMisses = 8;

        private static JsonKeys? s_last;

        // The hash of the keys of the last document written in two passes.
        private static ulong s_seen;

        private readonly byte[] _bytes;
        private readonly int[] _ends;
        private readonly int[] _ids;
        private int _misses;

        private JsonKeys(byte[] bytes, int[] ends, int[] ids, byte[] metadata)
        {
            _bytes = bytes;
            _ends = ends;
            _ids = ids;
            Metadata = metadata;
        }

        /// <summary>The keys kept; null for none.</summary>
        internal static JsonKeys? Last => Volatile.Read(ref s_last);

        internal byte[] Metadata { get; }

        internal int Count => _ids.Length;

        /// <summary>The id of key <paramref name="index"/>, which <paramref name="reader"/> is at; -1 when it is another.</summary>
        internal int IdAt(int index, ref Utf8JsonReader reader)
        {
            if (index >= _ids.Length || reader.ValueIsEscaped)
            {
                return -1;
            }

            int start = index == 0 ? 0 : _ends[index - 1];
            return reader.ValueSpan.SequenceEqual(_bytes.AsSpan(start, _ends[index] - start)) ? _ids[index] : -1;
        }

        /// <summary>Tells whether a document named <paramref name="keys"/>.</summary>
        internal static void Met(JsonKeys keys, bool same)
        {
            if (!same)
            {
                if (++keys._misses >= MostMisses)
                {
                    Interlocked.CompareExchange(ref s_last, null, keys);
                }

                return;
            }

            // The document before the next one names these: another's keys, met between two of them, take their place only
            // when two in a row name them. Each is written once it has something to change, for the threads that read them.
            if (keys._misses != 0)
            {
                keys._misses = 0;
                Atomic.Write(ref s_seen, 0);
            }
        }

        /// <summary>
        /// Keeps the keys of a document, their <paramref name="bytes"/> one after another, when the one before it named the
        /// same.
        /// </summary>
        internal static void Keep(ReadOnlySpan<byte> bytes, ReadOnlySpan<Occurrence> occurrences, ReadOnlySpan<int> ids, byte[] metadata)
        {
            if (occurrences.Length > MostKeys || bytes.Length > MostBytes)
            {
                return;
            }

            ulong hash = XxHash3.HashToUInt64(bytes, occurrences.Length);
            if (Atomic.Read(ref s_seen) != hash)
            {
                Atomic.Write(ref s_seen, hash);
                return;
            }

            int[] ends = new int[occurrences.Length];
            foreach (Occurrence key in occurrences)
            {
                ends[key.Index] = key.Start + key.Length;
            }

            Volatile.Write(ref s_last, new JsonKeys(bytes.ToArray(), ends, ids.ToArray(), metadata));
        }
    }

    /// <summary>A member of a container being written: its key's id, and where its value's bytes lie.</summary>
    private readonly record struct Member(int Id, int Start, int Length);

    /// <summary>Keys in the standard's order, their bytes in the keys gathered.</summary>
    private readonly struct KeyBytes(byte[] keys) : IComparer<Occurrence>
    {
        public int Compare(Occurrence x, Occurrence y) =>
            keys.AsSpan(x.Start, x.Length).SequenceCompareTo(keys.AsSpan(y.Start, y.Length));
    }

    /// <summary>10^38, the first unscaled value past the 38 digits a decimal holds.</summary>
    private static readonly Int128 DecimalLimit = Int128.Parse("100000000000000000000000000000000000000", CultureInfo.InvariantCulture);

    /// <summary>A value as JSON text.</summary>
    internal static string Json(ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> value)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter json = new(buffer))
        {
            WriteJson(json, metadata, value);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
