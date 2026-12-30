using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Paging;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// Rows of any columns as bytes: how the rows of a store lie in a page (<see cref="RowPager"/>), read back into a store alike
/// (<see cref="RowPageReader"/>). A column after the other: which of its values are there, then the values, those of the rows
/// asked for, in that order.
/// </summary>
internal static class StoredRows
{
    /// <summary>
    /// Writes <paramref name="rows"/> of <paramref name="node"/>, in that order, a node <paramref name="store"/> built or one of
    /// its type.
    /// </summary>
    /// <exception cref="NotSupportedException">The column is of a type no result holds.</exception>
    internal static void Write(SpillBuffer into, ColumnStore store, CanonicalArena arena, int node, ReadOnlySpan<int> rows)
    {
        while (arena.RecordRef(node).Kind == CanonicalKind.Extension)
        {
            node = arena.GetNode(node).StorageIndex;
        }

        store = Unwrapped(store);
        if (store is NullStore)
        {
            return;
        }

        node = EncodedForms.Canonical(arena, node);
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        WriteBits(into, valid, rows, hasAll: valid.IsEmpty);
        switch (store)
        {
            case FixedStore fixedStore:
                WriteFixed(into, fixedStore.Width, ColumnData.Values(arena, node), rows);
                return;
            case BoolStore:
                WriteBits(into, ArenaWords.Bits(arena, node), rows, hasAll: false);
                return;
            case VarBinStore:
                WriteBytes(into, BytesBlock.Canonical(arena, node, out _), valid, rows);
                return;
            case FixedListStore list:
                WriteElements(into, list.Elements, arena, arena.GetNode(node).ElementsIndex, list.Size, rows);
                return;
            case ListStore list:
                WriteLists(into, list.Elements, arena, node, valid, rows);
                return;
            case StructStore structure:
                for (int c = 0; c < structure.Children.Length; c++)
                {
                    // Read again for each field: writing one may add nodes, which moves the records.
                    Write(into, structure.Children[c], arena, arena.GetNode(node).GetFieldIndex(c), rows);
                }

                return;
            default:
                throw new NotSupportedException($"A column of {store.Type} is not set aside.");
        }
    }

    /// <summary>Appends to <paramref name="store"/> the next <paramref name="rows"/> rows of <paramref name="from"/>, which one alike wrote.</summary>
    internal static void Read(ref SpillReader from, ColumnStore store, int rows)
    {
        store = Unwrapped(store);
        if (store is NullStore)
        {
            store.Count += rows;
            return;
        }

        ReadOnlySpan<ulong> valid = from.Read<byte>() == 0 ? default : Words(ref from, rows);
        switch (store)
        {
            case FixedStore fixedStore:
                fixedStore.AppendBytes(from.Bytes(checked(rows * fixedStore.Width)), valid);
                return;
            case BoolStore bools:
                _ = from.Read<byte>();
                bools.AppendBits(Words(ref from, rows), rows, valid);
                return;
            case VarBinStore bytes:
            {
                int length = from.Read<int>();
                ReadOnlySpan<int> sizes = MemoryMarshal.Cast<byte, int>(from.Bytes(rows * sizeof(int)));
                bytes.AppendPacked(sizes, from.Bytes(length), valid);
                return;
            }

            case FixedListStore list:
            {
                int first = list.Count;
                Read(ref from, list.Elements, checked(rows * list.Size));
                list.Count += rows;
                if (!valid.IsEmpty)
                {
                    list.AppendedValidity(first, valid, rows);
                }

                return;
            }

            case ListStore list:
            {
                int elements = from.Read<int>();
                ReadOnlySpan<int> counts = MemoryMarshal.Cast<byte, int>(from.Bytes(rows * sizeof(int)));
                Read(ref from, list.Elements, elements);
                list.AppendLists(counts, valid);
                return;
            }

            case StructStore structure:
            {
                int first = structure.Rows;
                foreach (ColumnStore child in structure.Children)
                {
                    Read(ref from, child, rows);
                }

                structure.AppendedWhole(first, rows, valid);
                return;
            }

            default:
                throw new NotSupportedException($"A column of {store.Type} is not set aside.");
        }
    }

    private static ColumnStore Unwrapped(ColumnStore store)
    {
        while (store is ExtensionStore extension)
        {
            store = extension.Storage;
        }

        return store;
    }

    private static ReadOnlySpan<ulong> Words(ref SpillReader from, int rows) =>
        MemoryMarshal.Cast<byte, ulong>(from.Bytes(((rows + 63) >> 6) * sizeof(ulong)));

    /// <summary>Whether the bits are written, then those of <paramref name="rows"/>, 64 to a word; none when each of them is set.</summary>
    private static void WriteBits(SpillBuffer into, ReadOnlySpan<ulong> bits, ReadOnlySpan<int> rows, bool hasAll)
    {
        into.Write((byte)(hasAll ? 0 : 1));
        if (hasAll)
        {
            return;
        }

        Span<ulong> words = MemoryMarshal.Cast<byte, ulong>(into.Take(((rows.Length + 63) >> 6) * sizeof(ulong)));
        for (int w = 0; w < words.Length; w++)
        {
            ReadOnlySpan<int> some = rows[(w << 6)..Math.Min(rows.Length, (w + 1) << 6)];
            ulong word = 0;
            for (int i = 0; i < some.Length; i++)
            {
                word |= ((bits[some[i] >> 6] >> (some[i] & 63)) & 1) << i;
            }

            words[w] = word;
        }
    }

    private static void WriteFixed(SpillBuffer into, int width, ReadOnlySpan<byte> values, ReadOnlySpan<int> rows)
    {
        Span<byte> written = into.Take(checked(rows.Length * width));
        switch (width)
        {
            case 1:
                Gather(values, rows, written);
                return;
            case 2:
                Gather(MemoryMarshal.Cast<byte, ushort>(values), rows, MemoryMarshal.Cast<byte, ushort>(written));
                return;
            case 4:
                Gather(MemoryMarshal.Cast<byte, uint>(values), rows, MemoryMarshal.Cast<byte, uint>(written));
                return;
            case 8:
                Gather(MemoryMarshal.Cast<byte, ulong>(values), rows, MemoryMarshal.Cast<byte, ulong>(written));
                return;
            case 16:
                Gather(MemoryMarshal.Cast<byte, UInt128>(values), rows, MemoryMarshal.Cast<byte, UInt128>(written));
                return;
            default:
                for (int i = 0; i < rows.Length; i++)
                {
                    values.Slice(rows[i] * width, width).CopyTo(written[(i * width)..]);
                }

                return;
        }
    }

    private static void Gather<T>(ReadOnlySpan<T> values, ReadOnlySpan<int> rows, Span<T> into)
        where T : unmanaged
    {
        into = into[..rows.Length];
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = values[rows[i]];
        }
    }

    /// <summary>The bytes of all the values, their sizes, then the bytes one value after the other; a null has none.</summary>
    private static void WriteBytes(SpillBuffer into, scoped in BytesBlock block, ReadOnlySpan<ulong> valid, ReadOnlySpan<int> rows)
    {
        int at = into.Length;
        into.Write(0);
        Span<int> sizes = MemoryMarshal.Cast<byte, int>(into.Take(rows.Length * sizeof(int)));
        long length = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            sizes[i] = IsValid(valid, rows[i]) ? block.SizeOf(rows[i]) : 0;
            length += sizes[i];
        }

        into.Patch(at, checked((int)length));
        Span<byte> bytes = into.Take((int)length);
        for (int i = 0; i < rows.Length; i++)
        {
            if (IsValid(valid, rows[i]))
            {
                ReadOnlySpan<byte> value = block[rows[i]];
                value.CopyTo(bytes);
                bytes = bytes[value.Length..];
            }
        }
    }

    private static void WriteElements(SpillBuffer into, ColumnStore elements, CanonicalArena arena, int node, int size, ReadOnlySpan<int> rows)
    {
        Block<int> places = Blocks.Rent<int>(Math.Max(1, checked(rows.Length * size)));
        try
        {
            int at = 0;
            foreach (int row in rows)
            {
                for (int e = 0; e < size; e++)
                {
                    places[at++] = (row * size) + e;
                }
            }

            Write(into, elements, arena, node, places.AsSpan(0, at));
        }
        finally
        {
            Blocks.Return(places);
        }
    }

    /// <summary>The elements of all the lists, how many each has, then the elements one list after the other; a null has none.</summary>
    private static void WriteLists(SpillBuffer into, ColumnStore elements, CanonicalArena arena, int node, ReadOnlySpan<ulong> valid, ReadOnlySpan<int> rows)
    {
        CanonicalNode view = arena.GetNode(node);
        int inner = view.ElementsIndex;
        Block<long> words = Blocks.Rent<long>(Math.Max(1, 2 * view.Length));
        Block<int> places = default;
        try
        {
            Span<long> offsets = words.AsSpan(0, view.Length);
            Span<long> sizes = words.AsSpan(view.Length, view.Length);
            CanonicalSupport.ReadIntegers(view.Offsets.Span, view.OffsetPType, 0, offsets);
            CanonicalSupport.ReadIntegers(view.Sizes.Span, view.SizePType, 0, sizes);
            long total = 0;
            foreach (int row in rows)
            {
                total += IsValid(valid, row) ? sizes[row] : 0;
            }

            into.Write(checked((int)total));
            Span<int> counts = MemoryMarshal.Cast<byte, int>(into.Take(rows.Length * sizeof(int)));
            places = Blocks.Rent<int>((int)Math.Max(1, total));
            int at = 0;
            for (int i = 0; i < rows.Length; i++)
            {
                counts[i] = IsValid(valid, rows[i]) ? (int)sizes[rows[i]] : 0;
                int first = checked((int)offsets[rows[i]]);
                for (int e = 0; e < counts[i]; e++)
                {
                    places[at++] = first + e;
                }
            }

            Write(into, elements, arena, inner, places.AsSpan(0, at));
        }
        finally
        {
            Blocks.Return(words);
            Blocks.Return(places);
        }
    }

    private static bool IsValid(ReadOnlySpan<ulong> valid, int row) => valid.IsEmpty || ((valid[row >> 6] >> (row & 63)) & 1) != 0;
}

/// <summary>
/// What every chunk of rows begins by, and how one that no page holds is cut over several: the first piece after the head,
/// the others a page each.
/// </summary>
internal static class RowChunk
{
    /// <summary>The bytes before a chunk: its length, and how many rows it holds.</summary>
    internal const int Head = 2 * sizeof(int);

    internal static void WriteHead(Span<byte> at, int length, int rows)
    {
        MemoryMarshal.Write(at, length);
        MemoryMarshal.Write(at[sizeof(int)..], rows);
    }
}

/// <summary>
/// Sets rows aside in a queue of pages, in the order they are given: a chunk of them a page, a row no page holds over as many
/// as it takes. It stops where a page is refused, and goes on from there.
/// </summary>
internal sealed class RowPager
{
    private readonly SpillBuffer _buffer = new SpillBuffer();
    private Block _page;

    // The rows a page is expected to take, by what the last one weighed.
    private int _aim = 1_024;

    // A chunk aside, its rows, and how much of it is in pages.
    private int _rowsAside;
    private int _copied;

    /// <summary>The bytes of the longest chunk so far.</summary>
    internal int Longest { get; private set; }

    /// <summary>
    /// Sets aside in <paramref name="into"/> the <paramref name="rows"/> of <paramref name="node"/>, a node of the type of
    /// <paramref name="store"/>, but the first <paramref name="written"/>, which it counts up.
    /// </summary>
    /// <returns><see langword="false"/> when a page is refused, which <paramref name="step"/> then waits for: called again with the same rows, it goes on.</returns>
    internal bool TryWrite(in Step step, Spool into, ColumnStore store, CanonicalArena arena, int node, ReadOnlySpan<int> rows, ref int written)
    {
        int room = step.Space.Work.PageBytes - RowChunk.Head;
        while (true)
        {
            if (_rowsAside > 0)
            {
                if (!TryCopyAside(in step, into))
                {
                    return false;
                }

                written += _rowsAside;
                _rowsAside = 0;
            }

            if (written == rows.Length)
            {
                step.Return(ref _page);
                _buffer.Release();
                return true;
            }

            if (_page.IsEmpty && !step.TryRentPage(out _page))
            {
                return false;
            }

            ReadOnlySpan<int> left = rows[written..];
            int count = Fill(step.Space.ArrayOf(_page), store, arena, node, left, room);
            int length = _buffer.Length;
            Longest = Math.Max(Longest, length);
            if (_buffer.IsAside)
            {
                (_rowsAside, _copied) = (count, 0);
                continue;
            }

            RowChunk.WriteHead(step.Span(_page), length, count);
            SetAside(in step, into, RowChunk.Head + length);
            written += count;
        }
    }

    /// <summary>Writes as many of the <paramref name="rows"/> in <paramref name="page"/> as it takes, about; how many. One it does not take goes aside.</summary>
    private int Fill(byte[] page, ColumnStore store, CanonicalArena arena, int node, ReadOnlySpan<int> rows, int room)
    {
        int count = Math.Min(_aim, rows.Length);
        bool grew = false;
        while (true)
        {
            _buffer.Begin(page, RowChunk.Head);
            StoredRows.Write(_buffer, store, arena, node, rows[..count]);
            int length = Math.Max(1, _buffer.Length);

            // A sixteenth less than its length says, the rows not being all alike.
            int fitting = (int)Math.Clamp((long)count * room / length * 15 / 16, 1, rows.Length);
            if (_buffer.IsAside && count > 1)
            {
                count = Math.Min(fitting, count - 1);
                grew = true;
                continue;
            }

            if (!grew && length < room / 2 && count < rows.Length)
            {
                count = Math.Max(fitting, count + 1);
                grew = true;
                continue;
            }

            _aim = Math.Max(1, (int)Math.Min(int.MaxValue, (long)count * room / length * 15 / 16));
            return count;
        }
    }

    /// <summary>Copies the chunk aside, one row's, over as many pages as it takes.</summary>
    private bool TryCopyAside(in Step step, Spool into)
    {
        ReadOnlySpan<byte> chunk = _buffer.Chunk;
        while (_copied < chunk.Length)
        {
            if (_page.IsEmpty && !step.TryRentPage(out _page))
            {
                return false;
            }

            Span<byte> page = step.Span(_page);
            int head = _copied == 0 ? RowChunk.Head : 0;
            if (head > 0)
            {
                RowChunk.WriteHead(page, chunk.Length, _rowsAside);
            }

            int copied = Math.Min(chunk.Length - _copied, page.Length - head);
            chunk.Slice(_copied, copied).CopyTo(page[head..]);
            _copied += copied;
            SetAside(in step, into, head + copied);
        }

        return true;
    }

    /// <summary>The page goes to the queue; one less than half full as a block of its size, when there is room for one.</summary>
    private void SetAside(in Step step, Spool into, int used)
    {
        if (used <= _page.Length / 2 && step.TryRentSpare(used, out Block cut))
        {
            step.Span(_page)[..used].CopyTo(step.Span(cut));
            into.Add(in step, ref cut, used);
            return;
        }

        into.Add(in step, ref _page, used);
    }
}

/// <summary>
/// Reads back what a <see cref="RowPager"/> set aside in a queue, a chunk at a time, all in the steps of one space; what it
/// had taken and its reader did not read goes back to the front of the queue when the space is to give its room.
/// </summary>
internal sealed class RowPageReader(Spool run)
{
    /// <summary>What <see cref="Read"/> gives when the next chunk is not in memory yet, or has no room there: at another step, it is.</summary>
    internal const int NotNow = -1;

    private readonly SpillBuffer _buffer = new SpillBuffer();

    // The page taken, and the head of the chunk that begins in it; no head read for no row.
    private Block _page;
    private int _used;
    private int _length;
    private int _rows;

    // A chunk over several pages, put together, and how much of it is there.
    private Block _whole;
    private int _copied;

    // The bytes of a chunk cut over several pages that are still to go back.
    private int _back;

    /// <summary>
    /// The rows of the next chunk, read into <paramref name="into"/>, emptied first; 0 past the last, or <see cref="NotNow"/>.
    /// The chunk is the reader's until <see cref="Done"/>: read again, it is the same.
    /// </summary>
    /// <param name="step">The step.</param>
    /// <param name="into">A store like the one the rows were in, counted in the step's space.</param>
    /// <param name="landing">What to wait for before the next step, a page on its way to the disk; null most of the time.</param>
    internal int Read(in Step step, ColumnStore into, out Task? landing)
    {
        landing = null;
        while (_rows == 0 || _copied < _length)
        {
            if (_page.IsEmpty)
            {
                landing = run.TryTake(in step, out SpooledPage next);
                if (landing is not null)
                {
                    return NotNow;
                }

                if (next.IsNone)
                {
                    return _rows == 0 ? 0 : throw new InvalidOperationException("A chunk of rows ends before its last page.");
                }

                (_page, _used) = (next.Page, next.Used);
            }

            if (step.Space.Away > 0)
            {
                // Read back from the disk before the next step.
                return NotNow;
            }

            Span<byte> page = step.Span(_page)[.._used];
            if (_rows == 0)
            {
                _length = MemoryMarshal.Read<int>(page);
                _rows = MemoryMarshal.Read<int>(page[sizeof(int)..]);
            }

            int head = _copied == 0 ? RowChunk.Head : 0;
            if (head + _length <= _used && _copied == 0)
            {
                return TryDecode(in step, page.Slice(head, _length), into);
            }

            if (_whole.IsEmpty && !step.TryRent(_length, out _whole))
            {
                return NotNow;
            }

            page[head..].CopyTo(step.Span(_whole)[_copied..]);
            _copied += _used - head;
            step.Return(ref _page);
        }

        return TryDecode(in step, step.Span(_whole), into);
    }

    /// <summary>The chunk last read is its reader's: the next one is read next.</summary>
    internal void Done(in Step step)
    {
        step.Return(ref _page);
        step.Return(ref _whole);
        _rows = 0;
        _length = 0;
        _copied = 0;
    }

    /// <summary>What was taken of the queue and not read goes back to its front; false when a page is refused.</summary>
    internal bool TryPutBack(in Step step)
    {
        if (!_page.IsEmpty)
        {
            // The last page taken, after those a chunk was being put together from.
            run.PutBack(in step, ref _page, _used);
        }

        if (!TryPutBack(in step, _whole.IsEmpty ? default : step.Span(_whole), _length, _rows, ref _copied))
        {
            return false;
        }

        step.Return(ref _whole);
        _rows = 0;
        _length = 0;
        return true;
    }

    /// <summary>
    /// <paramref name="rows"/> of <paramref name="node"/>, those of the chunk last read that its reader has not, go back to the
    /// front of the queue; false when a page is refused: called again with the same rows, it goes on.
    /// </summary>
    internal bool TryPutBack(in Step step, ColumnStore store, CanonicalArena arena, int node, ReadOnlySpan<int> rows)
    {
        if (_back == 0)
        {
            if (_page.IsEmpty && !step.TryRentPage(out _page))
            {
                return false;
            }

            _buffer.Begin(step.Space.ArrayOf(_page), RowChunk.Head);
            StoredRows.Write(_buffer, store, arena, node, rows);
            if (!_buffer.IsAside)
            {
                RowChunk.WriteHead(step.Span(_page), _buffer.Length, rows.Length);
                run.PutBack(in step, ref _page, RowChunk.Head + _buffer.Length);
                _buffer.Release();
                return true;
            }

            _back = _buffer.Length;
        }

        if (!TryPutBack(in step, _buffer.Chunk, _buffer.Length, rows.Length, ref _back))
        {
            return false;
        }

        _buffer.Release();
        return true;
    }

    /// <summary>
    /// The first <paramref name="left"/> bytes of a chunk of <paramref name="length"/>, cut over several pages, go back to the
    /// front of the queue: the last piece first.
    /// </summary>
    private bool TryPutBack(in Step step, ReadOnlySpan<byte> chunk, int length, int rows, ref int left)
    {
        int pageBytes = step.Space.Work.PageBytes;
        int first = pageBytes - RowChunk.Head;
        while (left > 0)
        {
            if (_page.IsEmpty && !step.TryRentPage(out _page))
            {
                return false;
            }

            int from = left <= first ? 0 : first + ((left - first - 1) / pageBytes * pageBytes);
            int head = from == 0 ? RowChunk.Head : 0;
            Span<byte> page = step.Span(_page);
            if (head > 0)
            {
                RowChunk.WriteHead(page, length, rows);
            }

            chunk[from..left].CopyTo(page[head..]);
            int used = head + left - from;
            left = from;
            run.PutBack(in step, ref _page, used);
        }

        return true;
    }

    private int TryDecode(in Step step, ReadOnlySpan<byte> chunk, ColumnStore into)
    {
        into.Truncate(0);
        try
        {
            SpillReader reader = new SpillReader(chunk);
            StoredRows.Read(ref reader, into, _rows);
            return _rows;
        }
        catch (VortexMemoryException) when (step.Space.IsRefused)
        {
            into.Truncate(0);
            return NotNow;
        }
    }
}
