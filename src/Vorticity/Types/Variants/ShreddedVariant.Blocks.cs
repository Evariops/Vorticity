using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Writing;

namespace Vorticity.Types.Variants;

/// <content>
/// The rows of an object of leaves put back together a block of them at a time, a key after the other: the keys' values are
/// sized over the rows that hold each, every row's object is laid where the one before it ends, then each key, in the order
/// of the names, puts its id, its offset and its value where each row that holds it has come to.
/// </content>
/// <remarks>
/// <para>
/// A row at a time, each key held is another column's presences, views and values, a dozen cache lines a key and two
/// branches on its kind: 396 ns a row of six keys among sixteen shredded. A key at a time, a column is read once for the
/// rows of the block that hold it, in one loop of its kind: 93 ns (2026-12-25).
/// </para>
/// <para>
/// The bytes are those <see cref="WriteOneByOne"/> writes, row for row. A block leaves it what it does not lay, a row the
/// standard refuses first of all, so that what is told is what is wrong of the first row that is.
/// </para>
/// </remarks>
internal sealed partial class ShreddedVariant
{
    /// <summary>
    /// The rows of a block, whose cursors, slots and objects written stay in a core's first two caches. Blocks of 1,024 took a
    /// third longer where rows hold 6 keys of 16 shredded and half as long again where they hold 150 of 200; blocks of 128,
    /// 7% longer where they hold 12 of 200, whose columns are then turned to twice as often (2026-12-25).
    /// </summary>
    private const int BlockRows = 256;

    private const int BlockWords = BlockRows / 64;

    /// <summary>The fewest rows to rebuild a block is written a key at a time for: its scratch costs what about six rows gain (2026-12-25).</summary>
    private const int LeastRows = 8;

    /// <summary>The most keys of an object whose blocks are written a key at a time: with <see cref="MostBlockBytes"/> each at most, a row's sum holds them.</summary>
    private const int MostBlockKeys = 4096;

    /// <summary>The most bytes a block writes a key at a time, which a cursor holds beside a width.</summary>
    private const int MostBlockBytes = 1 << 27;

    /// <summary>A row's bytes of values, under the keys it holds: added at once, a key's value to both.</summary>
    private const int CountShift = 40;

    // The scratch of the blocks, rented by the first one of a batch and given back with the batch's values (EndSlices).
    private ScratchBlock<long> _sized;
    private ScratchBlock<RowCursor> _cursors;
    private ScratchBlock<RowNames> _names;
    private ScratchBlock<ushort> _slots;
    private ScratchBlock<int> _ends;
    private ScratchBlock<Kept> _kept;
    private ScratchBlock<int> _chains;

    /// <summary>A field of the object a row's value holds beside its shredded keys, put before the key its name comes before.</summary>
    private unsafe struct Kept
    {
        /// <summary>Its value, in a buffer of the arena, which does not move.</summary>
        internal byte* Value;
        internal int Length;

        /// <summary>The next one put before the same key, 0 for none, and one past its place otherwise.</summary>
        internal int Next;
        internal ushort Row;
        internal byte Id;
    }

    /// <summary>Where a row's next key goes, from the first byte of the block: its id, its offset and its value.</summary>
    private struct RowCursor
    {
        internal int Id;
        internal int Offset;
        internal int Value;

        /// <summary>The start of the row's values, which its offsets count from, over two bits for an offset's bytes less one.</summary>
        internal int Values;
    }

    /// <summary>The dictionary of a row whose metadata is its own, and the id its next key is looked for at first.</summary>
    private unsafe struct RowNames
    {
        /// <summary>The metadata, in a buffer of the arena, which does not move.</summary>
        internal byte* Metadata;
        internal int Length;

        /// <summary>Where the strings start in it, past the header and the offsets.</summary>
        internal int Strings;
        internal int Count;
        internal int Next;

        /// <summary>The bytes of an offset; negative when the strings are not sorted.</summary>
        internal int Width;
    }

    /// <summary>Gives back the scratch of the blocks.</summary>
    private void EndBlocks()
    {
        Scratch.Return(ref _sized);
        Scratch.Return(ref _cursors);
        Scratch.Return(ref _names);
        Scratch.Return(ref _slots);
        Scratch.Return(ref _ends);
        Scratch.Return(ref _kept);
        Scratch.Return(ref _chains);
    }

    /// <summary>
    /// Writes the values and the views of the <paramref name="rows"/> rows from <paramref name="from"/>, at most
    /// <see cref="BlockRows"/> of the <paramref name="slice"/> of the group, of which <paramref name="rebuilt"/> tells those
    /// to rebuild and <paramref name="same"/> those that view the value of the row before. False, and nothing written, for
    /// rows to be written one by one.
    /// </summary>
    private bool WriteBlock(
        Shred root, int from, int rows, int slice, ReadOnlySpan<ulong> rebuilt, ReadOnlySpan<ulong> same, Span<byte> into,
        ReadOnlySpan<byte> values, ReadOnlySpan<byte> metadataViews, ReadOnlySpan<VortexBuffer> metadataBuffers, int own)
    {
        int start = _used;
        Scratch.Grow(ref _sized, rows);
        Span<long> sized = _sized.AsSpan(0, rows);
        bool laid;
        try
        {
            laid = WriteObjects(root, from, slice, rebuilt, sized, metadataViews, metadataBuffers);
        }
        catch (VortexException e) when (e is VortexFormatException or VortexUnsupportedException)
        {
            // Of a value or a metadata that does not read; which row is wrong first is for the rows written one by one to tell.
            laid = false;
        }

        if (!laid)
        {
            _used = start;
            return false;
        }

        // Each row's view, of the object laid for it, once its bytes are there: a short one's are in its view.
        int at = start;
        for (int row = 0; row < rows; row++)
        {
            Span<byte> view = into.Slice((from + row) * ViewSize, ViewSize);
            if (((rebuilt[row >> 6] >> (row & 63)) & 1) != 0)
            {
                int length = (int)sized[row];
                CanonicalSupport.WriteView(ref MemoryMarshal.GetReference(view), ref _scratch[at], length, own, at);
                at += length;
            }
            else if (((same[row >> 6] >> (row & 63)) & 1) != 0)
            {
                into.Slice((from + row - 1) * ViewSize, ViewSize).CopyTo(view);
            }
            else
            {
                AsItIs(root, from + row, view, values);
            }
        }

        return true;
    }

    /// <summary>
    /// Appends the objects of the rows <paramref name="rebuilt"/> of a block, one after the other, and leaves the length of
    /// each in <paramref name="sized"/>. False, or a refusal, for a block to be written a row at a time.
    /// </summary>
    private bool WriteObjects(
        Shred root, int from, int slice, ReadOnlySpan<ulong> rebuilt, Span<long> sized, ReadOnlySpan<byte> metadataViews,
        ReadOnlySpan<VortexBuffer> metadataBuffers)
    {
        int start = _used;
        Scratch.Grow(ref _cursors, sized.Length);
        Scratch.Grow(ref _ends, (2 * root.Fields.Length) + 1);
        Span<RowCursor> cursors = _cursors.AsSpan(0, sized.Length);
        sized.Clear();
        if (!OneMetadata(from, rebuilt, metadataViews, metadataBuffers, out ReadOnlySpan<byte> metadata))
        {
            Scratch.Grow(ref _names, sized.Length);
            if (!ReadNames(from, rebuilt, metadataViews, metadataBuffers))
            {
                return false;
            }

            metadata = default;
        }

        ulong residual = 0;
        for (int w = 0; w < rebuilt.Length && root.Value >= 0; w++)
        {
            residual |= rebuilt[w] & root.ValuePresent.Word((from >> 6) + w, slice);
        }

        VariantDictionary dictionary = metadata.IsEmpty ? default : Dictionary(metadata);
        bool named = metadata.IsEmpty;
        return dictionary.Count <= OneByteIds
            && SizeKeys(root, from, slice, rebuilt, sized)
            && (residual == 0 || ListKept(root, from, slice, rebuilt, in dictionary, named, sized))
            && LayRows(rebuilt, sized, cursors)
            && WriteKeys(root, from, start, cursors, in dictionary, named, residual != 0);
    }

    /// <summary>Whether the rows to rebuild all hold the bytes of one metadata, <paramref name="metadata"/>.</summary>
    private static bool OneMetadata(
        int from, ReadOnlySpan<ulong> rebuilt, ReadOnlySpan<byte> views, ReadOnlySpan<VortexBuffer> buffers, out ReadOnlySpan<byte> metadata)
    {
        metadata = default;
        UInt128 last = default;
        ReadOnlySpan<UInt128> seen = MemoryMarshal.Cast<byte, UInt128>(views)[from..];
        for (int w = 0; w < rebuilt.Length; w++)
        {
            for (ulong bits = rebuilt[w]; bits != 0; bits &= bits - 1)
            {
                int row = (w << 6) + BitOperations.TrailingZeroCount(bits);
                UInt128 view = seen[row];
                if (metadata.IsEmpty)
                {
                    metadata = BlockStatsPass.Value(buffers, views, from + row);
                    if (metadata.IsEmpty)
                    {
                        return false;
                    }
                }
                else if (view != last && !BlockStatsPass.Value(buffers, views, from + row).SequenceEqual(metadata))
                {
                    return false;
                }

                last = view;
            }
        }

        return true;
    }

    /// <summary>The dictionary of each row to rebuild; false for one whose header does not read, or that names more keys than an id of one byte tells.</summary>
    private unsafe bool ReadNames(int from, ReadOnlySpan<ulong> rebuilt, ReadOnlySpan<byte> views, ReadOnlySpan<VortexBuffer> buffers)
    {
        Span<RowNames> names = _names;
        for (int w = 0; w < rebuilt.Length; w++)
        {
            for (ulong bits = rebuilt[w]; bits != 0; bits &= bits - 1)
            {
                int row = (w << 6) + BitOperations.TrailingZeroCount(bits);
                ReadOnlySpan<byte> metadata = BlockStatsPass.Value(buffers, views, from + row);
                if (!VariantDictionary.TryLayout(metadata, out int width, out int count, out int strings) || count > OneByteIds)
                {
                    return false;
                }

                names[row] = new RowNames
                {
                    Metadata = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(metadata)),
                    Length = metadata.Length,
                    Strings = strings,
                    Count = count,
                    Width = VariantDictionary.IsSorted(metadata) ? width : -width,
                };
            }
        }

        return true;
    }

    /// <summary>
    /// Lists the rows to rebuild that hold each key, those that hold it typed, then those that hold its value as written
    /// (<see cref="_slots"/>, <see cref="_ends"/>), and adds what each takes to its row's <paramref name="sized"/>. False for
    /// a key held both ways, or as an empty value.
    /// </summary>
    private bool SizeKeys(Shred root, int from, int slice, ReadOnlySpan<ulong> rebuilt, Span<long> sized)
    {
        Shred[] fields = root.Fields;
        Span<int> ends = _ends;
        int first = from >> 6;
        int count = 0;
        ends[0] = 0;
        for (int f = 0; f < fields.Length; f++)
        {
            Shred field = fields[f];
            int typed = count;
            if (field.Typed >= 0)
            {
                count = Hold(field, in field.TypedPresent, first, slice, rebuilt, count);
                if (count > typed && !SizeTyped(field, from, _slots.AsSpan(typed, count - typed), sized))
                {
                    return false;
                }
            }

            ends[(2 * f) + 1] = count;
            if (field.Value >= 0)
            {
                int valued = count;
                count = Hold(field, in field.ValuePresent, first, slice, rebuilt, count);
                if (count > valued && !SizeValues(field, from, _slots.AsSpan(valued, count - valued), sized))
                {
                    return false;
                }

                if (count > valued && valued > typed && Meet(field, first, slice, rebuilt))
                {
                    return false;
                }
            }

            ends[(2 * f) + 2] = count;
        }

        return true;
    }

    /// <summary>Lists from <paramref name="count"/> the rows to rebuild that hold <paramref name="field"/> as <paramref name="present"/> says; their end.</summary>
    private int Hold(Shred field, in Present present, int first, int slice, ReadOnlySpan<ulong> rebuilt, int count)
    {
        for (int w = 0; w < rebuilt.Length; w++)
        {
            ulong held = rebuilt[w];
            if (held == 0 || (held &= present.Word(first + w, slice)) == 0 || (held &= field.Group.Word(first + w, slice)) == 0)
            {
                continue;
            }

            if (_slots.Length < count + 64)
            {
                Scratch.GrowKeeping(ref _slots, count + 64);
            }

            ref ushort slots = ref _slots[0];
            int row = w << 6;
            do
            {
                Unsafe.Add(ref slots, count++) = (ushort)(row + BitOperations.TrailingZeroCount(held));
                held &= held - 1;
            }
            while (held != 0);
        }

        return count;
    }

    /// <summary>Whether a row to rebuild holds <paramref name="field"/> both typed and as a value.</summary>
    private static bool Meet(Shred field, int first, int slice, ReadOnlySpan<ulong> rebuilt)
    {
        ulong both = 0;
        for (int w = 0; w < rebuilt.Length; w++)
        {
            both |= rebuilt[w] & field.Group.Word(first + w, slice) & field.TypedPresent.Word(first + w, slice) & field.ValuePresent.Word(first + w, slice);
        }

        return both != 0;
    }

    /// <summary>Adds what the typed values of <paramref name="field"/> take. False for a text longer than a block takes.</summary>
    private static bool SizeTyped(Shred field, int from, ReadOnlySpan<ushort> slots, Span<long> sized)
    {
        int size = FixedSize(field);
        if (size != 0)
        {
            foreach (ushort slot in slots)
            {
                sized[slot] += (1L << CountShift) + size;
            }

            return true;
        }

        ReadOnlySpan<int> views = MemoryMarshal.Cast<byte, int>(field.Data.Span[(from * ViewSize)..]);
        int shortest = field.Kind == ShredKind.String ? ParquetVariant.MaxShortString : -1;
        int lengths = 0;
        foreach (ushort slot in slots)
        {
            int length = views[slot * (ViewSize / sizeof(int))];
            sized[slot] += (1L << CountShift) + (length <= shortest ? 1 : 5) + (uint)length;
            lengths |= length;
        }

        return (uint)lengths < MostBlockBytes;
    }

    /// <summary>Adds what the values of <paramref name="field"/> held as written take. False for an empty one, or one longer than a block takes.</summary>
    private static bool SizeValues(Shred field, int from, ReadOnlySpan<ushort> slots, Span<long> sized)
    {
        ReadOnlySpan<int> views = MemoryMarshal.Cast<byte, int>(field.ValueViews.Span[(from * ViewSize)..]);
        uint largest = 0;
        foreach (ushort slot in slots)
        {
            // One less, so that an empty value is past the most a block takes, as a negative length is.
            uint length = (uint)views[slot * (ViewSize / sizeof(int))];
            sized[slot] += (1L << CountShift) + length;
            largest = Math.Max(largest, length - 1);
        }

        return largest < MostBlockBytes;
    }

    /// <summary>
    /// Lists the fields of the objects the rows to rebuild hold as their value, each under the key its name comes before
    /// (<see cref="_chains"/>), and adds what each takes to its row's <paramref name="sized"/>. False for a value that is no
    /// object, or one whose names are not in order, or are shredded.
    /// </summary>
    private unsafe bool ListKept(
        Shred root, int from, int slice, ReadOnlySpan<ulong> rebuilt, scoped in VariantDictionary shared, bool named, Span<long> sized)
    {
        int keys = root.Fields.Length;
        Scratch.Grow(ref _chains, 2 * (keys + 1));
        Span<int> heads = _chains.AsSpan(0, keys + 1);
        Span<int> tails = _chains.AsSpan(keys + 1, keys + 1);
        heads.Clear();
        int count = 0;
        for (int w = 0; w < rebuilt.Length; w++)
        {
            for (ulong bits = rebuilt[w] & root.ValuePresent.Word((from >> 6) + w, slice); bits != 0; bits &= bits - 1)
            {
                int row = (w << 6) + BitOperations.TrailingZeroCount(bits);
                ReadOnlySpan<byte> value = ValueAt(root, from + row);
                if (value.IsEmpty || (value[0] & 0x03) != ParquetVariant.BasicObject)
                {
                    return false;
                }

                VariantDictionary dictionary = named
                    ? VariantDictionary.Read(new ReadOnlySpan<byte>(_names[row].Metadata, _names[row].Length))
                    : shared;
                VariantNested unshredded = VariantNested.Read(value);
                if (_kept.Length < count + unshredded.Count)
                {
                    Scratch.GrowKeeping(ref _kept, count + unshredded.Count);
                }

                Span<Kept> kept = _kept;
                ReadOnlySpan<byte> previous = default;
                int bound = 0;
                for (int i = 0; i < unshredded.Count; i++)
                {
                    int id = unshredded.IdAt(i);
                    ReadOnlySpan<byte> name = dictionary[id];
                    if (i > 0 && previous.SequenceCompareTo(name) >= 0)
                    {
                        return false;
                    }

                    previous = name;
                    (bound, bool same) = Bound(root.Names, bound, name);
                    ReadOnlySpan<byte> field = unshredded.ValueAt(i);
                    if (same || field.Length > MostBlockBytes)
                    {
                        return false;
                    }

                    sized[row] += (1L << CountShift) + field.Length;
                    kept[count] = new Kept
                    {
                        Value = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(field)),
                        Length = field.Length,
                        Row = (ushort)row,
                        Id = (byte)id,
                    };
                    count++;
                    if (heads[bound] == 0)
                    {
                        heads[bound] = count;
                    }
                    else
                    {
                        kept[tails[bound] - 1].Next = count;
                    }

                    tails[bound] = count;
                }
            }
        }

        return true;
    }

    /// <summary>Puts the fields listed from <paramref name="next"/> on in their rows.</summary>
    private unsafe void PlaceKept(int next, bool named, Span<RowCursor> cursors, Span<byte> into)
    {
        Span<Kept> kept = _kept;
        Span<RowNames> names = _names;
        while (next != 0)
        {
            ref Kept field = ref kept[next - 1];
            ref RowCursor cursor = ref cursors[field.Row];
            Place(ref cursor, field.Id, into);
            new ReadOnlySpan<byte>(field.Value, field.Length).CopyTo(into[cursor.Value..]);
            cursor.Value += field.Length;
            if (named)
            {
                names[field.Row].Next = field.Id + 1;
            }

            next = field.Next;
        }
    }

    /// <summary>
    /// Lays the object of each row to rebuild after the one before it, from what its keys take (<paramref name="sized"/>):
    /// its header, its count and its last offset written, its cursors set, its whole length left in
    /// <paramref name="sized"/>. False for objects past what a cursor tells.
    /// </summary>
    private bool LayRows(ReadOnlySpan<ulong> rebuilt, Span<long> sized, Span<RowCursor> cursors)
    {
        int start = _used;
        for (int w = 0; w < rebuilt.Length; w++)
        {
            for (ulong bits = rebuilt[w]; bits != 0; bits &= bits - 1)
            {
                int row = (w << 6) + BitOperations.TrailingZeroCount(bits);
                int count = (int)(sized[row] >> CountShift);
                long bytes = sized[row] & ((1L << CountShift) - 1);
                if (bytes > MostBlockBytes)
                {
                    return false;
                }

                int size = (int)bytes;
                int countWidth = count > byte.MaxValue ? 4 : 1;
                int offsetWidth = ParquetVariant.WidthOf((uint)size);
                int header = 1 + countWidth + count + ((count + 1) * offsetWidth);
                if (_used - start > MostBlockBytes - header - size)
                {
                    return false;
                }

                Reserve(header + size);
                Span<byte> object_ = _scratch.AsSpan(_used, header);
                object_[0] = ObjectHeader(countWidth, 1, offsetWidth);
                int at = 1;
                ParquetVariant.Put(object_, ref at, (uint)count, countWidth);
                int last = header - offsetWidth;
                ParquetVariant.Put(object_, ref last, (uint)size, offsetWidth);
                int first = _used - start;
                cursors[row] = new RowCursor
                {
                    Id = first + 1 + countWidth,
                    Offset = first + 1 + countWidth + count,
                    Value = first + header,
                    Values = ((first + header) << 2) | (offsetWidth - 1),
                };
                sized[row] = header + size;
                _used += header + size;
            }
        }

        return true;
    }

    /// <summary>Puts each key in the rows that hold it, in the order of the names. False for a key a row's metadata does not name, or a decimal past its width.</summary>
    private bool WriteKeys(Shred root, int from, int start, Span<RowCursor> cursors, scoped in VariantDictionary dictionary, bool named, bool residual)
    {
        Span<byte> into = _scratch.AsSpan(start, _used - start);
        ReadOnlySpan<int> ends = _ends;
        if (!named)
        {
            _ = Ids(root);
        }

        for (int f = 0; f < root.Fields.Length; f++)
        {
            int typed = ends[2 * f];
            int valued = ends[(2 * f) + 1];
            int end = ends[(2 * f) + 2];
            if (residual)
            {
                PlaceKept(_chains[f], named, cursors, into);
            }

            if (typed == end)
            {
                continue;
            }

            ReadOnlySpan<ushort> slots = _slots.AsSpan(typed, end - typed);
            if (named)
            {
                if (!PlaceNames(root.Names[f], slots, cursors, into))
                {
                    return false;
                }
            }
            else
            {
                int id = IdOf(root, f, in dictionary);
                if (id < 0)
                {
                    return false;
                }

                foreach (ushort slot in slots)
                {
                    Place(ref cursors[slot], (byte)id, into);
                }
            }

            Shred field = root.Fields[f];
            if (valued > typed && !WriteTyped(field, from, slots[..(valued - typed)], cursors, into))
            {
                return false;
            }

            if (end > valued)
            {
                WriteValues(field, from, slots[(valued - typed)..], cursors, into);
            }
        }

        if (residual)
        {
            PlaceKept(_chains[root.Fields.Length], named, cursors, into);
        }

        return true;
    }

    /// <summary>Puts a key's id and the offset of its value where <paramref name="cursor"/> says, and moves past them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Place(ref RowCursor cursor, byte id, Span<byte> into)
    {
        into[cursor.Id++] = id;
        uint offset = (uint)(cursor.Value - (cursor.Values >> 2));
        int width = cursor.Values & 0x03;
        if (width <= 1)
        {
            // One byte or two without a branch, which rows of about 256 bytes would take either way: the last byte, then the first.
            into[cursor.Offset + width] = (byte)(offset >> (8 * width));
            into[cursor.Offset] = (byte)offset;
            cursor.Offset += width + 1;
            return;
        }

        ParquetVariant.Put(into, ref cursor.Offset, offset, width + 1);
    }

    /// <summary>Puts the key <paramref name="name"/> in the rows <paramref name="slots"/>, each under the id its own metadata gives it. False for one whose metadata lacks it.</summary>
    private unsafe bool PlaceNames(ReadOnlySpan<byte> name, ReadOnlySpan<ushort> slots, Span<RowCursor> cursors, Span<byte> into)
    {
        Span<RowNames> names = _names;
        foreach (ushort slot in slots)
        {
            ref RowNames row = ref names[slot];
            int next = row.Next;
            int id = -1;
            if (row.Width > 0 && next < row.Count)
            {
                int width = row.Width;
                byte* offsets = row.Metadata + 1 + width + (next * width);
                uint first;
                uint last;
                if (width == 1)
                {
                    first = offsets[0];
                    last = offsets[1];
                }
                else
                {
                    first = ParquetVariant.Unsigned(new ReadOnlySpan<byte>(offsets, width));
                    last = ParquetVariant.Unsigned(new ReadOnlySpan<byte>(offsets + width, width));
                }

                // In this order: past an end before its start, the length wraps to the name's and the string lies past 4 GB.
                if (first <= last && last - first == (uint)name.Length && last <= (uint)(row.Length - row.Strings)
                    && new ReadOnlySpan<byte>(row.Metadata + row.Strings + first, name.Length).SequenceEqual(name))
                {
                    id = next;
                }
            }

            if (id < 0)
            {
                id = VariantDictionary.Read(new ReadOnlySpan<byte>(row.Metadata, row.Length)).Find(name);
                if (id < 0)
                {
                    return false;
                }
            }

            row.Next = id + 1;
            Place(ref cursors[slot], (byte)id, into);
        }

        return true;
    }

    /// <summary>Writes the typed values of <paramref name="field"/> at the rows <paramref name="slots"/>. False for a decimal past its width.</summary>
    private static bool WriteTyped(Shred field, int from, ReadOnlySpan<ushort> slots, Span<RowCursor> cursors, Span<byte> into)
    {
        switch (field.Kind)
        {
            case ShredKind.Bool:
                WriteBools(field, from, slots, cursors, into);
                return true;

            case ShredKind.Fixed:
                switch (field.Width)
                {
                    case 1:
                        WriteFixed<byte>(field, from, slots, cursors, into);
                        break;
                    case 2:
                        WriteFixed<ushort>(field, from, slots, cursors, into);
                        break;
                    case 4:
                        WriteFixed<uint>(field, from, slots, cursors, into);
                        break;
                    case 8:
                        WriteFixed<ulong>(field, from, slots, cursors, into);
                        break;
                    default:
                        WriteFixed<UInt128>(field, from, slots, cursors, into);
                        break;
                }

                return true;

            case ShredKind.Decimal:
                return WriteDecimals(field, from, slots, cursors, into);

            default:
                WriteTexts(field, from, slots, cursors, into);
                return true;
        }
    }

    private static void WriteBools(Shred field, int from, ReadOnlySpan<ushort> slots, Span<RowCursor> cursors, Span<byte> into)
    {
        ReadOnlySpan<byte> bits = field.Data.Span;
        int offset = field.BitOffset + from;
        foreach (ushort slot in slots)
        {
            int bit = offset + slot;
            into[cursors[slot].Value++] = ParquetVariant.Primitive(2 - ((bits[bit >> 3] >> (bit & 7)) & 1));
        }
    }

    private static void WriteFixed<T>(Shred field, int from, ReadOnlySpan<ushort> slots, Span<RowCursor> cursors, Span<byte> into)
        where T : unmanaged
    {
        ReadOnlySpan<T> values = MemoryMarshal.Cast<byte, T>(field.Data.Span)[from..];
        byte header = ParquetVariant.Primitive(field.TypeId);
        foreach (ushort slot in slots)
        {
            ref int at = ref cursors[slot].Value;
            Span<byte> target = into.Slice(at, 1 + Unsafe.SizeOf<T>());
            target[0] = header;
            Unsafe.WriteUnaligned(ref target[1], values[slot]);
            at += 1 + Unsafe.SizeOf<T>();
        }
    }

    private static bool WriteDecimals(Shred field, int from, ReadOnlySpan<ushort> slots, Span<RowCursor> cursors, Span<byte> into)
    {
        byte header = ParquetVariant.Primitive(field.TypeId);
        foreach (ushort slot in slots)
        {
            ref int at = ref cursors[slot].Value;
            Span<byte> target = into.Slice(at, 2 + field.Width);
            target[0] = header;
            target[1] = field.Scale;
            if (!TryUnscaled(field, from + slot, target[2..], out _))
            {
                return false;
            }

            at += target.Length;
        }

        return true;
    }

    /// <summary>Writes the texts or the bytes of <paramref name="field"/>, a short text's length in its header, any other's in the four bytes past it.</summary>
    private static void WriteTexts(Shred field, int from, ReadOnlySpan<ushort> slots, Span<RowCursor> cursors, Span<byte> into)
    {
        ReadOnlySpan<byte> views = field.Data.Span[(from * ViewSize)..];
        ReadOnlySpan<VortexBuffer> buffers = field.DataBuffers.AsSpan(0, field.DataBufferCount);
        byte header = ParquetVariant.Primitive(field.TypeId);
        int shortest = field.Kind == ShredKind.String ? ParquetVariant.MaxShortString : -1;
        foreach (ushort slot in slots)
        {
            ref int at = ref cursors[slot].Value;
            int length = BinaryPrimitives.ReadInt32LittleEndian(views[(slot * ViewSize)..]);
            int head = 1;
            if (length <= shortest)
            {
                into[at] = (byte)((length << 2) | ParquetVariant.BasicShortString);
            }
            else
            {
                head = 5;
                into[at] = header;
                BinaryPrimitives.WriteInt32LittleEndian(into[(at + 1)..], length);
            }

            Span<byte> target = into.Slice(at + head, length);
            if (length <= CanonicalSupport.MaxInlineViewLength)
            {
                CopyShort(ref MemoryMarshal.GetReference(target), ref MemoryMarshal.GetReference(views.Slice((slot * ViewSize) + 4, 12)), length);
            }
            else
            {
                BlockStatsPass.Value(buffers, views, slot).CopyTo(target);
            }

            at += head + length;
        }
    }

    /// <summary>Copies the at most twelve bytes a view holds, as words that overlap: a general copy costs a call more than the bytes it moves.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyShort(ref byte target, ref byte source, int length)
    {
        if (length >= 4)
        {
            Unsafe.WriteUnaligned(ref target, Unsafe.ReadUnaligned<uint>(ref source));
            if (length > 8)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, 4), Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, 4)));
            }

            Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, length - 4), Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, length - 4)));
        }
        else if (length > 0)
        {
            target = source;
            Unsafe.Add(ref target, length >> 1) = Unsafe.Add(ref source, length >> 1);
            Unsafe.Add(ref target, length - 1) = Unsafe.Add(ref source, length - 1);
        }
    }

    /// <summary>Writes the values of <paramref name="field"/> its value column holds, as they are.</summary>
    private static void WriteValues(Shred field, int from, ReadOnlySpan<ushort> slots, Span<RowCursor> cursors, Span<byte> into)
    {
        ReadOnlySpan<byte> views = field.ValueViews.Span[(from * ViewSize)..];
        ReadOnlySpan<VortexBuffer> buffers = field.ValueBuffers.AsSpan(0, field.ValueBufferCount);
        foreach (ushort slot in slots)
        {
            ref int at = ref cursors[slot].Value;
            ReadOnlySpan<byte> value = BlockStatsPass.Value(buffers, views, slot);
            value.CopyTo(into[at..]);
            at += value.Length;
        }
    }
}
