using System;
using System.Numerics;
using Vorticity.Buffers;
using Vorticity.Serialization.Protobuf;

namespace Vorticity.Indexes;

/// <summary>
/// Where each value of a column lies, granule by granule (<see cref="IndexKinds.ColumnLocate"/>, spec D, 3): the column's
/// values in the order of their bytes, each with the granules it lies in, or none for a value that lies in so many of them
/// that a filter on it would spare nothing, <em>everywhere</em>. A filter on a value, a set of them or a prefix reads the
/// granules of its values alone, whatever column it is on and wherever the key puts them.
/// </summary>
/// <remarks>
/// Encoded as its version, the file's rows, the rows of a granule and its count of values, then each value: the bytes it
/// shares with the value before it, a count, and the rest, its length first; then its granules, their count shifted past
/// two bits that say how they are given: everywhere, a list of their gaps from the one before, or a map of a bit a granule.
/// A granule is the writer's block, the zone of the zone maps and the place of the sparse index.
/// <para>
/// Read, it stays those bytes, beside where each value's start and one value in <see cref="Stride"/> whole: a search takes
/// the last whole value before the one sought, then passes those after it by the bytes they share, and builds none.
/// </para>
/// </remarks>
internal sealed class ColumnLocate : IValueGranules
{
    private const byte Version = 1;

    // How a value's granules are given, in the two low bits of its count.
    private const int Everywhere = 0;
    private const int Listed = 1;
    private const int Mapped = 2;

    // One value in this many is held whole.
    private const int Stride = 8;

    private readonly byte[] _bytes;

    // Where each value starts in the bytes, then the whole values, and where each of those ends.
    private readonly int[] _entries;
    private readonly byte[] _whole;
    private readonly int[] _ends;

    private ColumnLocate(byte[] bytes, long rows, int granuleRows, int[] entries, byte[] whole, int[] ends)
    {
        _bytes = bytes;
        Rows = rows;
        GranuleRows = granuleRows;
        _entries = entries;
        _whole = whole;
        _ends = ends;
    }

    /// <summary>The file's rows.</summary>
    internal long Rows { get; }

    /// <summary>The rows of a granule.</summary>
    internal int GranuleRows { get; }

    /// <summary>The file's granules.</summary>
    internal int Granules => (int)((Rows + GranuleRows - 1) / GranuleRows);

    /// <summary>The count of values.</summary>
    internal int Count => _entries.Length;

    /// <summary>The values, in the order of their bytes, each rebuilt over the one before it.</summary>
    internal ValueWalk Values => new ValueWalk(this);

    /// <summary>The bytes the index holds in memory: the region's, where each value starts in them, and the values held whole.</summary>
    internal long Bytes => _bytes.Length + _whole.Length + ((_entries.Length + (long)_ends.Length) * sizeof(int));

    /// <summary>The place of <paramref name="value"/> among <see cref="Values"/>; -1 when the column holds no such value.</summary>
    internal int Find(ReadOnlySpan<byte> value)
    {
        int place = LowerBound(value, out _, out bool found);
        return found ? place : -1;
    }

    /// <summary>The places of the values that start with <paramref name="prefix"/>: a range of <see cref="Values"/>, ascending.</summary>
    internal (int First, int End) Prefixed(ReadOnlySpan<byte> prefix)
    {
        int first = LowerBound(prefix, out int common, out _);
        if (first == Count || common < prefix.Length)
        {
            return (first, first);
        }

        // One that shares the prefix with a value that starts with it starts with it too, and the first that shares less ends them.
        int end = first + 1;
        while (end < Count && SharedOf(end) >= prefix.Length)
        {
            end++;
        }

        return (first, end);
    }

    /// <summary>Whether the value at <paramref name="place"/> lies everywhere: no granule spared by it.</summary>
    internal bool IsEverywhere(int place) => (SetOf(place, out _) & 3) == Everywhere;

    /// <summary>The granules the value at <paramref name="place"/> lies in.</summary>
    internal int GranulesOf(int place) => (int)(SetOf(place, out _) >> 2);

    /// <summary>
    /// Sets in <paramref name="granules"/>, a bit a granule, those the value at <paramref name="place"/> lies in: every one
    /// for a value that lies everywhere.
    /// </summary>
    /// <exception cref="VortexFormatException">The value's granules do not decode.</exception>
    internal void Or(int place, Span<ulong> granules)
    {
        int count = Granules;

        // The vector loop stores unchecked: a map shorter than the locate's granules would be written past.
        ArgumentOutOfRangeException.ThrowIfLessThan(granules.Length, (count + 63) / 64, nameof(granules));
        ulong set = SetOf(place, out int at);
        switch ((int)(set & 3))
        {
            case Everywhere:
                Arrays.Decoders.Canonical.BitmapKernels.FillRange(System.Runtime.InteropServices.MemoryMarshal.AsBytes(granules), 0, count, true);
                return;

            case Listed:
            {
                ReadOnlySpan<byte> bytes = _bytes;
                int met = (int)(set >> 2);
                long granule = -1;
                for (int i = 0; i < met; i++)
                {
                    granule += (long)Varint(bytes, ref at) + 1;
                    if ((ulong)granule >= (ulong)count)
                    {
                        throw new VortexFormatException($"A value's granule {granule} lies past the {count} of the file.");
                    }

                    granules[(int)(granule >> 6)] |= 1UL << (int)(granule & 63);
                }

                return;
            }

            default:
            {
                // The value's map or-ed in a vector at a time: a prefix ors in every value of its range.
                ReadOnlySpan<byte> map = _bytes.AsSpan(at, (count + 7) / 8);
                Span<byte> into = System.Runtime.InteropServices.MemoryMarshal.AsBytes(granules);
                int i = 0;
                if (System.Numerics.Vector.IsHardwareAccelerated)
                {
                    ref byte from = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(map);
                    ref byte to = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(into);
                    for (; i <= map.Length - System.Numerics.Vector<byte>.Count; i += System.Numerics.Vector<byte>.Count)
                    {
                        (System.Numerics.Vector.LoadUnsafe(ref from, (nuint)i) | System.Numerics.Vector.LoadUnsafe(ref to, (nuint)i))
                            .StoreUnsafe(ref to, (nuint)i);
                    }
                }

                for (; i < map.Length; i++)
                {
                    into[i] |= map[i];
                }

                return;
            }
        }
    }

    /// <inheritdoc/>
    int IValueGranules.Granules => Granules;

    /// <inheritdoc/>
    void IValueGranules.OrValue(ReadOnlySpan<byte> value, Span<ulong> granules)
    {
        if (Find(value) is int place and >= 0)
        {
            Or(place, granules);
        }
    }

    /// <inheritdoc/>
    bool IValueGranules.TryOrPrefix(ReadOnlySpan<byte> prefix, Span<ulong> granules)
    {
        (int first, int end) = Prefixed(prefix);
        for (int place = first; place < end; place++)
        {
            Or(place, granules);
        }

        return true;
    }

    /// <summary>
    /// The first place whose value does not come before <paramref name="value"/>, <see cref="Count"/> for none, the bytes
    /// the two share, and whether they are the same.
    /// </summary>
    private int LowerBound(ReadOnlySpan<byte> value, out int common, out bool found)
    {
        // The whole values that do not come after it: the last of them starts the only stride it may lie in.
        int low = 0;
        int high = _ends.Length;
        while (low < high)
        {
            int middle = (int)((uint)(low + high) >> 1);
            if (Whole(middle).SequenceCompareTo(value) <= 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        int next = Math.Min(low * Stride, Count);
        found = false;
        if (low > 0)
        {
            ReadOnlySpan<byte> whole = Whole(low - 1);
            common = whole.CommonPrefixLength(value);
            int place = (low - 1) * Stride;
            if (common == value.Length && common == whole.Length)
            {
                found = true;
                return place;
            }

            // Each value passed comes before the one sought and shares its first `common` bytes.
            while (++place < next)
            {
                int shared = SharedOf(place, out ReadOnlySpan<byte> rest);
                if (shared > common)
                {
                    // The value before it differs from the one sought within what they share: so does it.
                    continue;
                }

                if (shared < common)
                {
                    // Past the value before it where that one is still the bytes sought.
                    common = shared;
                    return place;
                }

                int more = rest.CommonPrefixLength(value[common..]);
                common += more;
                if (common == value.Length)
                {
                    found = more == rest.Length;
                    return place;
                }

                if (more < rest.Length && rest[more] > value[common])
                {
                    return place;
                }
            }
        }

        common = next < Count ? Whole(low).CommonPrefixLength(value) : 0;
        return next;
    }

    /// <summary>The value of the first place of stride <paramref name="stride"/>.</summary>
    private ReadOnlySpan<byte> Whole(int stride)
    {
        int start = stride == 0 ? 0 : _ends[stride - 1];
        return _whole.AsSpan(start, _ends[stride] - start);
    }

    /// <summary>The bytes the value at <paramref name="place"/> shares with the one before it.</summary>
    private int SharedOf(int place)
    {
        int at = _entries[place];
        return (int)Varint(_bytes, ref at);
    }

    /// <summary>The bytes the value at <paramref name="place"/> shares with the one before it, and those after them.</summary>
    private int SharedOf(int place, out ReadOnlySpan<byte> rest)
    {
        int at = _entries[place];
        int shared = (int)Varint(_bytes, ref at);
        int length = (int)Varint(_bytes, ref at);
        rest = _bytes.AsSpan(at, length);
        return shared;
    }

    /// <summary>
    /// The count of the granules of the value at <paramref name="place"/>, past two bits that say how they are given, from
    /// <paramref name="at"/> on.
    /// </summary>
    private ulong SetOf(int place, out int at)
    {
        ReadOnlySpan<byte> bytes = _bytes;
        at = _entries[place];
        Varint(bytes, ref at);
        int length = (int)Varint(bytes, ref at);
        at += length;
        return Varint(bytes, ref at);
    }

    /// <summary>The index <paramref name="bytes"/> hold; null when they are no index this version reads.</summary>
    internal static ColumnLocate? From(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes[0] != Version)
        {
            return null;
        }

        Block<byte> previous = default;
        Block<byte> whole = default;
        try
        {
            ReadOnlySpan<byte> span = bytes;
            int at = 1;
            long rows = checked((long)Varint(span, ref at));
            int granuleRows = checked((int)Varint(span, ref at));
            int count = checked((int)Varint(span, ref at));
            if (granuleRows <= 0 || rows < 0 || count < 0 || count > bytes.Length)
            {
                return null;
            }

            int granules = (int)((rows + granuleRows - 1) / granuleRows);
            int[] entries = new int[count];
            int[] ends = new int[(count + Stride - 1) / Stride];
            int held = 0;
            int wholeBytes = 0;
            long rebuilt = 0;
            for (int v = 0; v < count; v++)
            {
                entries[v] = at;
                int shared = checked((int)Varint(span, ref at));
                int length = checked((int)Varint(span, ref at));

                // Each value shares a prefix of the one before, which front coding lets repeat for a few bytes into a
                // total that grows as the square of the region: held to what a decode is allowed.
                rebuilt += (long)shared + length;
                if (shared > held || length > span.Length - at || rebuilt > VortexLimits.DefaultMaxDecompressedBytes)
                {
                    return null;
                }

                // Ascending, and sharing what it says to the byte, which a search goes by: the value is the one before and
                // more, or differs from it, upwards, at the first byte it does not share.
                ReadOnlySpan<byte> rest = span.Slice(at, length);
                if (v > 0 && (length == 0 || (shared < held && rest[0] <= previous[shared])))
                {
                    return null;
                }

                at += length;
                held = shared + length;
                if (held > previous.Length)
                {
                    Blocks.Grow(ref previous, Blocks.Grown(held, previous.Length));
                }

                rest.CopyTo(previous.AsSpan(shared, length));
                if (v % Stride == 0)
                {
                    if (wholeBytes + (long)held > whole.Length)
                    {
                        Blocks.Grow(ref whole, Blocks.Grown(checked(wholeBytes + held), whole.Length));
                    }

                    previous.AsSpan(0, held).CopyTo(whole.AsSpan(wholeBytes, held));
                    ends[v / Stride] = wholeBytes += held;
                }

                ulong set = Varint(span, ref at);
                int kind = (int)(set & 3);
                int met = checked((int)(set >> 2));
                if (kind > Mapped || met > granules)
                {
                    return null;
                }

                if (kind == Listed)
                {
                    for (int i = 0; i < met; i++)
                    {
                        Varint(span, ref at);
                    }
                }
                else if (kind == Mapped)
                {
                    at = checked(at + ((granules + 7) / 8));
                }
            }

            return at == span.Length ? new ColumnLocate(bytes, rows, granuleRows, entries, whole.AsSpan(0, wholeBytes).ToArray(), ends) : null;
        }
        catch (Exception e) when (e is VortexFormatException or OverflowException)
        {
            return null;
        }
        finally
        {
            Blocks.Return(previous);
            Blocks.Return(whole);
        }
    }

    /// <summary>
    /// The bytes of the index of a file of <paramref name="rows"/> rows, granules of <paramref name="granuleRows"/>: the
    /// values <paramref name="values"/>, ascending by their bytes, each with its granules, ascending, from
    /// <paramref name="granules"/> at <paramref name="starts"/>; a value in more than <paramref name="most"/> of them lies
    /// everywhere. Each value's granules are given as the shorter of a list and a map.
    /// </summary>
    internal static byte[] ToBytes<TValues>(
        long rows, int granuleRows, TValues values, ReadOnlySpan<int> starts, ReadOnlySpan<int> granules, int most)
        where TValues : IValuesByNumber
    {
        int count = (int)((rows + granuleRows - 1) / granuleRows);
        int mapBytes = (count + 7) / 8;
        ProtoWriter writer = new ProtoWriter(64 + (values.Count * 8) + (granules.Length * 2));
        try
        {
            writer.WriteRawBytes([Version]);
            writer.WriteVarint((ulong)rows);
            writer.WriteVarint((ulong)granuleRows);
            writer.WriteVarint((ulong)values.Count);
            ReadOnlySpan<byte> previous = default;
            byte[] map = new byte[mapBytes];
            for (int v = 0; v < values.Count; v++)
            {
                ReadOnlySpan<byte> value = values[v];
                int shared = value.CommonPrefixLength(previous);
                writer.WriteVarint((ulong)shared);
                writer.WriteVarint((ulong)(value.Length - shared));
                writer.WriteRawBytes(value[shared..]);
                previous = value;

                ReadOnlySpan<int> own = granules[starts[v]..starts[v + 1]];
                if (own.Length > most)
                {
                    writer.WriteVarint(((ulong)own.Length << 2) | Everywhere);
                    continue;
                }

                int listBytes = 0;
                for (int i = 0, last = -1; i < own.Length; last = own[i++])
                {
                    listBytes += VarintBytes((uint)(own[i] - last - 1));
                }

                if (listBytes <= mapBytes)
                {
                    writer.WriteVarint(((ulong)own.Length << 2) | Listed);
                    for (int i = 0, last = -1; i < own.Length; last = own[i++])
                    {
                        writer.WriteVarint((ulong)(own[i] - last - 1));
                    }

                    continue;
                }

                writer.WriteVarint(((ulong)own.Length << 2) | Mapped);
                Array.Clear(map);
                foreach (int granule in own)
                {
                    map[granule >> 3] |= (byte)(1 << (granule & 7));
                }

                writer.WriteRawBytes(map);
            }

            return writer.WrittenSpan.ToArray();
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static int VarintBytes(uint value) => Math.Max(1, (38 - BitOperations.LeadingZeroCount(value)) / 7);

    /// <summary>The varint at <paramref name="at"/>, which moves past it.</summary>
    /// <exception cref="VortexFormatException">The bytes end inside it, or it runs past ten bytes.</exception>
    private static ulong Varint(ReadOnlySpan<byte> bytes, ref int at)
    {
        ulong value = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            if ((uint)at >= (uint)bytes.Length)
            {
                throw new VortexFormatException("An index of where values lie ends inside a varint.");
            }

            byte next = bytes[at++];
            value |= (ulong)(next & 0x7F) << shift;
            if (next < 0x80)
            {
                return value;
            }
        }

        throw new VortexFormatException("An index of where values lie holds a varint past ten bytes.");
    }

    /// <summary>A walk of an index's values, in the order of their bytes; one read is valid until the next.</summary>
    internal struct ValueWalk
    {
        private readonly ColumnLocate _locate;
        private byte[] _value;
        private int _length;
        private int _place;

        internal ValueWalk(ColumnLocate locate)
        {
            _locate = locate;
            _value = [];
            _place = -1;
        }

        /// <summary>The value the walk is at.</summary>
        public readonly ReadOnlySpan<byte> Current => _value.AsSpan(0, _length);

        /// <summary>This walk, which <c>foreach</c> takes a copy of.</summary>
        public readonly ValueWalk GetEnumerator() => this;

        /// <summary>Moves to the next value; false past the last.</summary>
        public bool MoveNext()
        {
            if (_place + 1 >= _locate.Count)
            {
                return false;
            }

            int shared = _locate.SharedOf(++_place, out ReadOnlySpan<byte> rest);
            _length = shared + rest.Length;
            if (_length > _value.Length)
            {
                Array.Resize(ref _value, Math.Max(_length, 2 * _value.Length));
            }

            rest.CopyTo(_value.AsSpan(shared));
            return true;
        }
    }
}
