using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Vorticity.Buffers;

namespace Vorticity.RowEncoding;

/// <summary>
/// Row keys produced by <see cref="RowEncoder"/>: byte strings whose <c>memcmp</c> order is the
/// tuple order of the columns they were built from. A key carries neither terminator nor length
/// prefix, so <see cref="Sizes"/> is part of the representation and not a convenience.
/// </summary>
/// <remarks>
/// Not a durable format: the byte layout may change between Vortex releases, so these bytes are
/// comparable only among keys produced by one version and never in a persisted index. The three
/// buffers are blocks of the pool, and <see cref="Dispose"/> returns them and invalidates every
/// span handed out.
/// </remarks>
public sealed class RowKeys : IEncodedKeys
{
    private Block<byte> _elements;
    private Block<int> _offsets;
    private Block<int> _sizes;
    private int _rowCount;
    private int _totalBytes;
    private bool _disposed;

    // The account its blocks and its sorts' scratch are counted in, the work's that encodes them; none, and nothing is.
    private readonly MemoryAccount? _account;

    internal RowKeys(Block<byte> elements, Block<int> offsets, Block<int> sizes, int rowCount, int totalBytes, MemoryAccount? account = null)
    {
        _elements = elements;
        _offsets = offsets;
        _sizes = sizes;
        _rowCount = rowCount;
        _totalBytes = totalBytes;
        _account = account;
    }

    /// <summary>How many rows were encoded.</summary>
    public int RowCount => _rowCount;

    /// <summary>The total number of encoded bytes across all rows.</summary>
    public int TotalBytes => _totalBytes;

    /// <summary>Every row's bytes, concatenated in row order.</summary>
    public ReadOnlySpan<byte> Elements => Live().AsSpan(0, _totalBytes);

    /// <summary>Where each row begins in <see cref="Elements"/>.</summary>
    public ReadOnlySpan<int> Offsets => _disposed ? ThrowDisposedInts() : _offsets.AsSpan(0, _rowCount);

    /// <summary>How many bytes each row occupies.</summary>
    public ReadOnlySpan<int> Sizes => _disposed ? ThrowDisposedInts() : _sizes.AsSpan(0, _rowCount);

    /// <summary>The key of the 0-based row <paramref name="index"/>, borrowed from this instance.</summary>
    /// <remarks>
    /// The index is checked once against the rows, which the offsets and the sizes hold, and read in them unchecked: a merge
    /// reads a key at each level of its heap, and the blocks' indexers checked each again, which made a merge of keys
    /// interleaved row by row 13 % slower than over arrays (2026-11-16). The bytes keep their check.
    /// </remarks>
    public ReadOnlySpan<byte> Row(int index)
    {
        if ((uint)index >= (uint)_rowCount)
        {
            ThrowRow(index);
        }

        Block<byte> elements = Live();
        int start = Unsafe.Add(ref _offsets.GetReference(), index);
        int size = Unsafe.Add(ref _sizes.GetReference(), index);
        return elements.AsSpan(start, size);
    }

    /// <summary>The first bytes of the key of row <paramref name="index"/>, to compare it by before its bytes.</summary>
    internal KeyLead Lead(int index)
    {
        if ((uint)index >= (uint)_rowCount)
        {
            ThrowRow(index);
        }

        return KeyLead.Of(Live(), Unsafe.Add(ref _offsets.GetReference(), index), Unsafe.Add(ref _sizes.GetReference(), index));
    }

    [DoesNotReturn]
    private void ThrowRow(int index) =>
        throw new ArgumentOutOfRangeException(nameof(index), index, $"A row of the {_rowCount} keys encoded.");

    /// <summary>Compares two rows the way a sort would: by their bytes.</summary>
    public int Compare(int left, int right) => Row(left).SequenceCompareTo(Row(right));

    /// <summary>
    /// Whether the rows come in ascending key order already, as rows written in the order of their time do: read until the
    /// first that does not, which in rows that come in no order is among the first few.
    /// </summary>
    internal bool IsAscending()
    {
        KeyLead before = _rowCount == 0 ? default : Lead(0);
        for (int row = 1; row < _rowCount; row++)
        {
            KeyLead lead = Lead(row);
            int order = KeyLead.Compare(before, lead);
            if (order > 0 || (order == 0 && Compare(row - 1, row) > 0))
            {
                return false;
            }

            before = lead;
        }

        return true;
    }

    /// <summary>
    /// Sorts <paramref name="indices"/> into ascending key order, which by construction is the
    /// tuple order the columns and their <see cref="RowSortField"/>s describe.
    /// </summary>
    public void SortIndices(Span<int> indices)
    {
        _ = Live();
        for (int i = 0; i < indices.Length; i++)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(indices[i]);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(indices[i], _rowCount);
        }

        // By the keys' bytes eight at a time (SortStable), not a comparison of whole keys at every step.
        SortStable(indices);
    }

    /// <summary>
    /// Sorts <paramref name="indices"/>, rows of these keys given in ascending order, into ascending key order, rows of
    /// one key in ascending order: the order of a stable sort, as <c>memcmp</c> orders the keys.
    /// </summary>
    /// <remarks>
    /// By eight bytes at a time: each row's next eight bytes read as a big-endian number, zeros past its end, and the rows
    /// sorted by them with a stable radix sort, which skips the digits no row changes; then each run of rows that share
    /// those bytes and go on past them sorted by the next eight that not all of them share. A run of a few rows is sorted by
    /// comparison, its rows' bytes from there on, then their places. A key shared by many rows costs a pass, not a
    /// comparison a row.
    /// </remarks>
    internal void SortStable(Span<int> indices)
    {
        Block<byte> elements = Live();
        if (indices.Length <= ComparedRows)
        {
            Compared(indices, elements, 0);
            return;
        }

        // Twenty bytes a row, as much as the keys of a part sorted whole: counted with them.
        Block<ulong> prefixes = default;
        Block<ulong> spare = default;
        Block<int> places = default;
        try
        {
            prefixes = Rent<ulong>(_account, indices.Length);
            spare = Rent<ulong>(_account, indices.Length);
            places = Rent<int>(_account, indices.Length);
            Radix(indices, prefixes, spare, places, elements, 0);
        }
        finally
        {
            Return(_account, prefixes);
            Return(_account, spare);
            Return(_account, places);
        }
    }

    // The rows of a run sorted by comparison rather than by another radix pass.
    private const int ComparedRows = 48;

    // The bytes of the keys the radix passes go down, a frame each eight: 64 frames, some ten kilobytes of stack. A bound on
    // the stack, not a cut-off of speed: past it the keys share 512 bytes, which a comparison reads at the speed of a copy.
    private const int RadixBytes = 512;

    /// <summary>The rows of <paramref name="indices"/> sorted by their bytes from <paramref name="at"/> on, then by their places.</summary>
    private void Radix(Span<int> indices, Span<ulong> prefixes, Span<ulong> spare, Span<int> places, Block<byte> elements, int at)
    {
        ReadOnlySpan<int> offsets = _offsets;
        ReadOnlySpan<int> sizes = _sizes;
        at += Shared(indices, elements, at);
        for (int i = 0; i < indices.Length; i++)
        {
            prefixes[i] = Prefix(elements, offsets[indices[i]], sizes[indices[i]], at);
        }

        RadixSort(prefixes, indices, spare, places);
        for (int start = 0, end; start < indices.Length; start = end)
        {
            end = start + 1;
            while (end < indices.Length && prefixes[end] == prefixes[start])
            {
                end++;
            }

            if (end - start < 2)
            {
                continue;
            }

            // Rows that share these eight bytes: all go on past them, or every one ends within them, the same key unless
            // one is a prefix of another, which a row encoding never makes; both are settled by comparison otherwise.
            int longer = 0;
            for (int i = start; i < end; i++)
            {
                longer += sizes[indices[i]] > at + sizeof(ulong) ? 1 : 0;
            }

            // A level a frame, down to RadixBytes: past them, a run sorted by comparison, whose depth Span.Sort bounds.
            // Without a floor, a run of keys sharing a text of 64 KiB went 8 400 frames down, past a thread's stack.
            Span<int> run = indices[start..end];
            if (longer == run.Length && run.Length > ComparedRows && at + sizeof(ulong) < RadixBytes)
            {
                Radix(run, prefixes[start..end], spare[start..end], places[start..end], elements, at + sizeof(ulong));
            }
            else if (longer > 0 || !SameSizes(run, sizes))
            {
                Compared(run, elements, at);
            }
        }
    }

    /// <summary>
    /// The bytes from <paramref name="at"/> on that the keys of every row of <paramref name="run"/> share, none of which
    /// orders them; 0 for fewer than eight.
    /// </summary>
    /// <remarks>
    /// A text is a key of blocks of 32 bytes padded with zeros, so rows of one text share its padding and what follows it:
    /// passed over eight bytes at a time, a key of two texts and an instant took ten levels to reach the instant, each a
    /// read of every row's key. The first row that shares less than a level ends it, so that keys which differ pay for two.
    /// </remarks>
    private int Shared(ReadOnlySpan<int> run, ReadOnlySpan<byte> elements, int at)
    {
        ReadOnlySpan<int> offsets = _offsets;
        ReadOnlySpan<int> sizes = _sizes;
        ReadOnlySpan<byte> shared = elements.Slice(offsets[run[0]] + at, sizes[run[0]] - at);
        for (int i = 1; i < run.Length && shared.Length >= sizeof(ulong); i++)
        {
            int row = run[i];
            shared = shared[..shared.CommonPrefixLength(elements.Slice(offsets[row] + at, sizes[row] - at))];
        }

        return shared.Length >= sizeof(ulong) ? shared.Length : 0;
    }

    /// <summary>Whether the rows of <paramref name="run"/> hold keys of one size.</summary>
    private static bool SameSizes(ReadOnlySpan<int> run, ReadOnlySpan<int> sizes)
    {
        int size = sizes[run[0]];
        foreach (int row in run)
        {
            if (sizes[row] != size)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The eight bytes of a key from <paramref name="at"/>, big-endian, zeros past its end.</summary>
    private static ulong Prefix(ReadOnlySpan<byte> elements, int offset, int size, int at)
    {
        int left = size - at;
        if (left >= sizeof(ulong))
        {
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(elements.Slice(offset + at, sizeof(ulong)));
        }

        ulong prefix = 0;
        for (int i = 0; i < left; i++)
        {
            prefix |= (ulong)elements[offset + at + i] << (56 - (8 * i));
        }

        return prefix;
    }

    /// <summary>
    /// Sorts <paramref name="keys"/>, and <paramref name="places"/> with them, by a stable least-significant-digit radix
    /// sort, through the spare arrays; the digits no key changes are skipped. Digits of sixteen bits for many keys, eight
    /// for fewer, whose counts would outweigh them.
    /// </summary>
    private static void RadixSort(Span<ulong> keys, Span<int> places, Span<ulong> spareKeys, Span<int> sparePlaces)
    {
        ulong first = keys[0];
        ulong varying = 0;
        foreach (ulong key in keys)
        {
            varying |= key ^ first;
        }

        if (varying == 0)
        {
            return;
        }

        // A digit of eight bits counts on the stack; one of sixteen, 256 kilobytes, in a block.
        int digitBits = keys.Length >= 1 << 16 ? 16 : 8;
        Block<int> rented = digitBits == 16 ? Blocks.Rent<int>(1 << 16) : default;
        try
        {
            Span<int> count = digitBits == 16 ? rented : stackalloc int[1 << 8];
            Span<ulong> fromKeys = keys;
            Span<int> fromPlaces = places;
            Span<ulong> toKeys = spareKeys;
            Span<int> toPlaces = sparePlaces;
            ulong digitMask = (1UL << digitBits) - 1;
            for (int shift = 0; shift < 64; shift += digitBits)
            {
                if (((varying >> shift) & digitMask) == 0)
                {
                    continue;
                }

                count.Clear();
                foreach (ulong key in fromKeys)
                {
                    count[(int)((key >> shift) & digitMask)]++;
                }

                int sum = 0;
                for (int digit = 0; digit < count.Length; digit++)
                {
                    int held = count[digit];
                    count[digit] = sum;
                    sum += held;
                }

                for (int i = 0; i < fromKeys.Length; i++)
                {
                    int to = count[(int)((fromKeys[i] >> shift) & digitMask)]++;
                    toKeys[to] = fromKeys[i];
                    toPlaces[to] = fromPlaces[i];
                }

                Span<ulong> keysWere = fromKeys;
                Span<int> placesWere = fromPlaces;
                fromKeys = toKeys;
                fromPlaces = toPlaces;
                toKeys = keysWere;
                toPlaces = placesWere;
            }

            // An odd number of passes leaves the sorted keys in the spare arrays.
            if (fromKeys != keys)
            {
                fromKeys.CopyTo(keys);
                fromPlaces.CopyTo(places);
            }
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    /// <summary>
    /// Sorts the rows of <paramref name="run"/> by their bytes from <paramref name="at"/> on, then their indices: by
    /// insertion when they are few, by an introsort otherwise.
    /// </summary>
    private void Compared(Span<int> run, Block<byte> elements, int at)
    {
        ByKeyThenIndex order = new ByKeyThenIndex(elements, _offsets, _sizes, at);
        if (run.Length > ComparedRows)
        {
            run.Sort(order);
            return;
        }

        for (int i = 1; i < run.Length; i++)
        {
            int row = run[i];
            int j = i - 1;
            while (j >= 0 && order.Compare(run[j], row) > 0)
            {
                run[j + 1] = run[j];
                j--;
            }

            run[j + 1] = row;
        }
    }

    /// <summary>
    /// Whether rows <paramref name="left"/> and <paramref name="right"/> hold one key: their bytes, which end where a key's
    /// last value ends.
    /// </summary>
    internal bool Same(int left, int right)
    {
        Block<byte> elements = Live();
        return elements.AsSpan(_offsets[left], _sizes[left]).SequenceEqual(elements.AsSpan(_offsets[right], _sizes[right]));
    }

    /// <summary>
    /// Room for the keys of <paramref name="rowCount"/> rows, the keys held let go: each row's size and start, its blocks
    /// kept where they are large enough, else rented larger, the smaller given back. Every span handed out becomes invalid.
    /// </summary>
    internal (Block<int> Sizes, Block<int> Offsets) Rows(int rowCount)
    {
        _ = Live();
        Room(_account, ref _sizes, rowCount);
        Room(_account, ref _offsets, rowCount);
        (_rowCount, _totalBytes) = (0, 0);
        return (_sizes, _offsets);
    }

    /// <summary>Room for <paramref name="totalBytes"/> bytes of keys, after <see cref="Rows"/>.</summary>
    internal Block<byte> Bytes(int totalBytes)
    {
        Room(_account, ref _elements, totalBytes);
        return _elements;
    }

    /// <summary>Holds the keys of <paramref name="rowCount"/> rows, <paramref name="totalBytes"/> bytes, written in the room made.</summary>
    internal void Hold(int rowCount, int totalBytes) => (_rowCount, _totalBytes) = (rowCount, totalBytes);

    /// <summary>
    /// A block of <paramref name="length"/> elements at least, what <paramref name="rented"/> held let go: within its bytes, or
    /// rented anew in <paramref name="account"/>.
    /// </summary>
    private static void Room<T>(MemoryAccount? account, ref Block<T> rented, int length)
        where T : unmanaged
    {
        int wanted = Math.Max(length, 1);
        if (wanted > rented.Capacity)
        {
            int grown = Math.Max(wanted, rented.Capacity * 2);
            Return(account, rented);
            rented = default;
            rented = Rent<T>(account, grown);
        }
        else if (wanted > rented.Length)
        {
            rented = rented.WithLength(rented.Capacity);
        }
    }

    /// <summary>A block of <paramref name="length"/> elements, counted in <paramref name="account"/> when there is one.</summary>
    /// <exception cref="VortexMemoryException">The account refuses the block.</exception>
    internal static Block<T> Rent<T>(MemoryAccount? account, int length)
        where T : unmanaged => account is null ? Blocks.Rent<T>(length) : Blocks.Rent<T>(account, length);

    /// <summary>Gives back a block <see cref="Rent{T}(MemoryAccount?, int)"/> handed out, its bytes to <paramref name="account"/>.</summary>
    internal static void Return<T>(MemoryAccount? account, Block<T> block)
        where T : unmanaged
    {
        if (account is null)
        {
            Blocks.Return(block);
        }
        else
        {
            Blocks.Return(account, block);
        }
    }

    /// <summary>Returns the pooled blocks. Every span handed out becomes invalid.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Return(_account, _elements);
        Return(_account, _offsets);
        Return(_account, _sizes);
        _elements = default;
        _offsets = default;
        _sizes = default;
    }

    private Block<byte> Live()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _elements;
    }

    private ReadOnlySpan<int> ThrowDisposedInts() => throw new ObjectDisposedException(nameof(RowKeys));

    /// <summary>
    /// A struct comparer over the keys' blocks, of their bytes from <c>at</c> on, the bytes before it equal; the rows of one
    /// key by their index.
    /// </summary>
    private readonly struct ByKeyThenIndex(Block<byte> elements, Block<int> offsets, Block<int> sizes, int at) : IComparer<int>
    {
        public int Compare(int left, int right)
        {
            int order = elements.AsSpan(offsets[left] + at, sizes[left] - at).SequenceCompareTo(elements.AsSpan(offsets[right] + at, sizes[right] - at));
            return order != 0 ? order : left.CompareTo(right);
        }
    }
}
