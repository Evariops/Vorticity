using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Vorticity.Buffers;
using Vorticity.Serialization;

namespace Vorticity.Aggregating;

/// <summary>
/// An approximate count of distinct values: a HyperLogLog of <c>2^14</c> registers over a fixed-seed
/// XXH3-64 of each value, an exact set of hashes while it holds few, and its count estimated by Ertl's
/// improved estimator, which needs no table of bias corrections and is the same bits on every machine.
/// </summary>
/// <remarks>
/// <para>
/// A register keeps the most leading zeros plus one that a hash of its index showed, and a merge keeps
/// each register's maximum, so a sketch merged in any order holds the same registers. Its form depends
/// on its content alone: the exact hashes while they number at most <see cref="ExactLimit"/>, the set
/// registers in a small open-addressing table while at most <see cref="SparseLimit"/> are set, all the
/// registers past that, 16 KiB. The relative standard error is about 0.81 %, <c>1.04 / √(2^14)</c>.
/// </para>
/// <para>
/// O. Ertl, <i>New cardinality estimation algorithms for HyperLogLog sketches</i> (2017), algorithm 6.
/// </para>
/// </remarks>
internal sealed class CardinalitySketch : IGroupSketch<CardinalitySketch>
{
    /// <summary>The register index's bits.</summary>
    internal const int Precision = 14;

    /// <summary>The hashes kept exactly, before registers take over.</summary>
    internal const int ExactLimit = 64;

    /// <summary>The registers kept in the table, at half its load at most, before all of them are: 8 KiB of table at most.</summary>
    internal const int SparseLimit = 1 << (Precision - 4);

    private const int Registers = 1 << Precision;
    private const int MaxRank = 64 - Precision + 1;
    private const int FirstTable = 128;

    // Exactly: the distinct hashes, in the order they came; null once registers hold the sketch.
    private ulong[]? _hashes = [];
    private int _exact;

    // Sparsely: the set registers, each ((index + 1) << 8) | rank, in an open-addressing table; 0 is empty.
    private int[]? _table;
    private int _set;

    // Densely: every register's rank.
    private byte[]? _dense;

    // The bytes of the three arrays, kept as each changes: a slot reads them before and after every value it adds.
    private long _held;

    /// <inheritdoc/>
    public static int ObjectBytes => IntPtr.Size == 8 ? 64 : 44;

    /// <summary>The bytes the sketch holds in its arrays.</summary>
    public long Bytes => _held;

    /// <inheritdoc/>
    public long Told { get; private set; }

    /// <summary>Every array of the sketch is its own, which no account counts.</summary>
    public long Untold()
    {
        long more = _held - Told;
        Told = _held;
        return more;
    }

    /// <summary>The bytes the sketch holds, counted from its arrays: what <see cref="Bytes"/> keeps.</summary>
    internal long CountedBytes =>
        ((long)(_hashes?.Length ?? 0) * sizeof(ulong)) + ((long)(_table?.Length ?? 0) * sizeof(int)) + (_dense?.Length ?? 0);

    /// <summary>Whether the sketch still counts exactly.</summary>
    internal bool IsExact => _hashes is not null;

    /// <summary>Adds the value whose hash is <paramref name="hash"/>.</summary>
    internal void Add(ulong hash)
    {
        if (_hashes is { } hashes)
        {
            // Kept in the order they came, searched on vectors: sorted at each insert, a binary search and a shift of the
            // hashes past it, for an order only what is written of the sketch reads (Write, Encode), which sorts them then.
            if (hashes.AsSpan(0, _exact).Contains(hash))
            {
                return;
            }

            if (_exact == ExactLimit)
            {
                Registered();
                Set(hash);
                return;
            }

            if (_exact == hashes.Length)
            {
                Array.Resize(ref _hashes, Math.Max(4, hashes.Length * 2));
                _held += (long)(_hashes.Length - hashes.Length) * sizeof(ulong);
                hashes = _hashes;
            }

            hashes[_exact++] = hash;
            return;
        }

        Set(hash);
    }

    /// <summary>Adds <paramref name="hashes"/>, distinct ones and <see cref="ExactLimit"/> at most: a sketch of no value keeps them in one array.</summary>
    internal void AddDistinct(ReadOnlySpan<ulong> hashes)
    {
        if (_hashes is not { } held || _exact > 0)
        {
            foreach (ulong hash in hashes)
            {
                Add(hash);
            }

            return;
        }

        if (hashes.Length > held.Length)
        {
            _hashes = new ulong[Math.Max(4, (int)BitOperations.RoundUpToPowerOf2((uint)hashes.Length))];
            _held += (long)(_hashes.Length - held.Length) * sizeof(ulong);
        }

        hashes.CopyTo(_hashes);
        _exact = hashes.Length;
    }

    /// <summary>Whether the sketch holds every register, its last form: what it holds then grows by no value.</summary>
    internal bool IsDense => _dense is not null;

    /// <summary>Adds values' hashes to a sketch that holds every register (<see cref="IsDense"/>).</summary>
    internal void RaiseAll(ReadOnlySpan<ulong> hashes)
    {
        Span<byte> dense = _dense!.AsSpan(0, Registers);
        ref byte registers = ref MemoryMarshal.GetReference(dense);
        foreach (ulong hash in hashes)
        {
            // An index of Precision bits, below the registers by its width.
            ref byte held = ref Unsafe.Add(ref registers, (nint)(hash >> (64 - Precision)));
            int rank = Rank(hash);
            if (rank > held)
            {
                held = (byte)rank;
            }
        }
    }

    /// <summary>The leading zeros of a hash past its index, plus one: the bit set under them stops the count at <see cref="MaxRank"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Rank(ulong hash) => BitOperations.LeadingZeroCount((hash << Precision) | (1UL << (Precision - 1))) + 1;

    /// <summary>Each of <paramref name="into"/>'s registers, <see cref="Registers"/> of them, raised to its fellow of <paramref name="other"/>.</summary>
    internal static void Greatest(Span<byte> into, ReadOnlySpan<byte> other)
    {
        ref byte to = ref MemoryMarshal.GetReference(into[..Registers]);
        ref byte from = ref MemoryMarshal.GetReference(other[..Registers]);
        nuint i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i < Registers; i += (nuint)Vector256<byte>.Count)
            {
                Vector256.Max(Vector256.LoadUnsafe(ref to, i), Vector256.LoadUnsafe(ref from, i)).StoreUnsafe(ref to, i);
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            for (; i < Registers; i += (nuint)Vector128<byte>.Count)
            {
                Vector128.Max(Vector128.LoadUnsafe(ref to, i), Vector128.LoadUnsafe(ref from, i)).StoreUnsafe(ref to, i);
            }
        }

        for (; i < Registers; i++)
        {
            Unsafe.Add(ref to, i) = Math.Max(Unsafe.Add(ref to, i), Unsafe.Add(ref from, i));
        }
    }

    /// <inheritdoc/>
    public bool IsEmpty => IsExact && _exact == 0;

    /// <summary><see cref="Merge"/>: a value met twice counts once, and <paramref name="other"/> keeps what it holds.</summary>
    public void Drain(CardinalitySketch other) => Merge(other);

    /// <inheritdoc/>
    public void Clear()
    {
        _hashes = [];
        _table = null;
        _dense = null;
        _exact = 0;
        _held = 0;
    }

    /// <summary>Merges <paramref name="other"/>: the union of their hashes, or each register's maximum.</summary>
    public void Merge(CardinalitySketch other)
    {
        if (other._hashes is { } theirs)
        {
            for (int i = 0; i < other._exact; i++)
            {
                Add(theirs[i]);
            }

            return;
        }

        Registered();
        if (other._dense is { } dense)
        {
            RaiseTo(dense);
            return;
        }

        foreach (int entry in other._table!)
        {
            if (entry != 0)
            {
                Raise((entry >> 8) - 1, (byte)entry);
            }
        }
    }

    /// <summary>The estimate, rounded; the exact count while the hashes are kept.</summary>
    internal long Estimate()
    {
        if (_hashes is not null)
        {
            return _exact;
        }

        // The registers by rank, then the estimator.
        Span<int> counts = stackalloc int[MaxRank + 1];
        if (_dense is { } dense)
        {
            // Neighbours of one rank, most of them, each to a count of its own: one count waits for its store before it is read again.
            Span<int> second = stackalloc int[MaxRank + 1];
            Span<int> third = stackalloc int[MaxRank + 1];
            Span<int> fourth = stackalloc int[MaxRank + 1];
            for (int i = 0; i + 4 <= dense.Length; i += 4)
            {
                counts[dense[i]]++;
                second[dense[i + 1]]++;
                third[dense[i + 2]]++;
                fourth[dense[i + 3]]++;
            }

            for (int rank = 0; rank < counts.Length; rank++)
            {
                counts[rank] += second[rank] + third[rank] + fourth[rank];
            }
        }
        else
        {
            counts[0] = Registers - _set;
            foreach (int entry in _table!)
            {
                if (entry != 0)
                {
                    counts[(byte)entry]++;
                }
            }
        }

        return (long)Math.Round(Indexes.HyperLogLog.Estimate(counts, Precision));
    }

    /// <summary>
    /// The sketch's words for a spill or a state: its form, then its hashes ascending, or its set
    /// registers ascending by index, each <c>(index &lt;&lt; 8) | rank</c>: the same words for the same
    /// content, whichever form held it.
    /// </summary>
    public void Write(Action<long> word)
    {
        if (_hashes is { } hashes)
        {
            Array.Sort(hashes, 0, _exact);
            word(0);
            word(_exact);
            for (int i = 0; i < _exact; i++)
            {
                word(unchecked((long)hashes[i]));
            }

            return;
        }

        word(1);
        List<long> entries = [];
        if (_dense is { } dense)
        {
            for (int i = 0; i < dense.Length; i++)
            {
                if (dense[i] != 0)
                {
                    entries.Add(((long)i << 8) | dense[i]);
                }
            }
        }
        else
        {
            foreach (int entry in _table!)
            {
                if (entry != 0)
                {
                    entries.Add(((long)((entry >> 8) - 1) << 8) | (byte)entry);
                }
            }

            entries.Sort();
        }

        word(entries.Count);
        foreach (long entry in entries)
        {
            word(entry);
        }
    }

    /// <summary>A sketch read back from <see cref="Write"/>'s words, a spill's or a test's.</summary>
    internal static CardinalitySketch Read<TWords>(ref TWords words)
        where TWords : IWordSource, allows ref struct
    {
        CardinalitySketch sketch = new CardinalitySketch();
        long form = words.NextWord();
        long entries = words.NextWord();
        if (form == 0)
        {
            for (long i = 0; i < entries; i++)
            {
                sketch.Add(unchecked((ulong)words.NextWord()));
            }

            return sketch;
        }

        sketch.Registered();
        for (long i = 0; i < entries; i++)
        {
            sketch.RaiseEntry(words.NextWord());
        }

        return sketch;
    }

    /// <summary>A sketch read back from the words <paramref name="word"/> hands out one at a time.</summary>
    internal static CardinalitySketch Read(Func<long> word)
    {
        WordsOf words = new WordsOf(word);
        return Read(ref words);
    }

    /// <summary>
    /// The sketch as a table of sketches holds it, the same bytes for the same content whichever form held it: a byte of
    /// its form, then its hashes ascending, 8 bytes each, behind their count; or its set registers ascending by index,
    /// each the gap from the one before and its rank in a byte, behind their count, two bytes a register where they lie
    /// close; or, past half of them set, every register's rank, a byte each.
    /// </summary>
    public void Encode(IBufferWriter<byte> into)
    {
        if (_hashes is { } held)
        {
            Array.Sort(held, 0, _exact);
            into.Advance(EncodeExact(held.AsSpan(0, _exact), into.GetSpan(ExactBytes(_exact))));
            return;
        }

        EncodeRegisters(into);
    }

    /// <summary>The bytes <see cref="Encode"/> writes of an exact sketch of <paramref name="hashes"/> at most.</summary>
    internal static int ExactBytes(int hashes) => 1 + Varint.MaxLength64 + (hashes * sizeof(ulong));

    /// <summary>
    /// What <see cref="Encode"/> writes of an exact sketch of <paramref name="hashes"/>, distinct and ascending, into
    /// <paramref name="into"/>, with no sketch made: its form, its count, its hashes. The bytes written.
    /// </summary>
    internal static int EncodeExact(ReadOnlySpan<ulong> hashes, Span<byte> into)
    {
        into[0] = ExactForm;
        int at = 1 + Varint.Write(into[1..], (ulong)hashes.Length);
        foreach (ulong hash in hashes)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(into[at..], hash);
            at += sizeof(ulong);
        }

        return at;
    }

    private void EncodeRegisters(IBufferWriter<byte> into)
    {
        int set = _dense is { } counted ? Registers - counted.AsSpan().Count((byte)0) : _set;
        if (set > Registers / 2)
        {
            Span<byte> all = into.GetSpan(1 + Registers);
            all[0] = DenseForm;
            Ranks(all.Slice(1, Registers));
            into.Advance(1 + Registers);
            return;
        }

        // The set registers in the order of their indexes, through a block of every rank.
        Block<byte> rented = Blocks.Rent<byte>(Registers);
        try
        {
            Span<byte> ranks = rented;
            Ranks(ranks);
            Span<byte> sparse = into.GetSpan(1 + Varint.MaxLength64 + (set * (Varint.MaxLength32 + 1)));
            sparse[0] = SparseForm;
            int at = 1 + Varint.Write(sparse[1..], (ulong)set);
            int previous = 0;
            for (int index = 0; index < Registers; index++)
            {
                if (ranks[index] != 0)
                {
                    at += Varint.Write(sparse[at..], (ulong)(index - previous));
                    sparse[at++] = ranks[index];
                    previous = index;
                }
            }

            into.Advance(at);
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    /// <summary>The hashes of an exact sketch <see cref="Encode"/> wrote, 8 bytes each; false for one of registers.</summary>
    /// <exception cref="VortexFormatException">The bytes do not hold a sketch.</exception>
    internal static bool TryReadExact(ReadOnlySpan<byte> bytes, out ReadOnlySpan<byte> hashes)
    {
        hashes = default;
        if (bytes.IsEmpty)
        {
            throw new VortexFormatException("A distinct sketch of no bytes.");
        }

        if (bytes[0] != ExactForm)
        {
            return false;
        }

        int at = 1;
        ulong count = Varint.Read64<Errors>(bytes, ref at);
        if (count > ExactLimit || (ulong)(bytes.Length - at) != count * sizeof(ulong))
        {
            throw new VortexFormatException($"A distinct sketch says {count} hashes in {bytes.Length - at} bytes.");
        }

        hashes = bytes[at..];
        return true;
    }

    /// <summary>
    /// Merges the sketch <see cref="Encode"/> wrote, as <see cref="Merge"/> merges a sketch: the union of their hashes,
    /// or each register's maximum, so that the sketch holds what adding the values of both would have made it hold.
    /// </summary>
    /// <exception cref="VortexFormatException">The bytes do not hold a sketch.</exception>
    public void MergeEncoded(ReadOnlySpan<byte> bytes)
    {
        if (TryReadExact(bytes, out ReadOnlySpan<byte> hashes))
        {
            for (; !hashes.IsEmpty; hashes = hashes[sizeof(ulong)..])
            {
                Add(BinaryPrimitives.ReadUInt64LittleEndian(hashes));
            }

            return;
        }

        int at = 1;
        switch (bytes[0])
        {
            case SparseForm:
            {
                ulong count = Varint.Read64<Errors>(bytes, ref at);
                if (count > Registers)
                {
                    throw new VortexFormatException($"A distinct sketch says {count} registers set of {Registers}.");
                }

                Registered();
                long index = 0;
                for (ulong e = 0; e < count; e++)
                {
                    // A gap past a long's range wraps the index below zero: refused with the ones past the sketch.
                    index += (long)Varint.Read64<Errors>(bytes, ref at);
                    if (index < 0 || index >= Registers || at >= bytes.Length || bytes[at] is 0 or > MaxRank)
                    {
                        throw new VortexFormatException($"A distinct sketch's register {index} is out of the sketch or of its ranks.");
                    }

                    Raise((int)index, bytes[at++]);
                }

                if (at != bytes.Length)
                {
                    throw new VortexFormatException($"A distinct sketch holds {bytes.Length - at} bytes past its registers.");
                }

                return;
            }

            case DenseForm:
            {
                if (bytes.Length != 1 + Registers)
                {
                    throw new VortexFormatException($"A dense distinct sketch of {bytes.Length - 1} bytes, not {Registers}.");
                }

                ReadOnlySpan<byte> ranks = bytes[1..];
                int wrong = ranks.IndexOfAnyExceptInRange((byte)0, (byte)MaxRank);
                if (wrong >= 0)
                {
                    throw new VortexFormatException($"A distinct sketch's register {wrong} has rank {ranks[wrong]}, past {MaxRank}.");
                }

                Registered();
                RaiseTo(ranks);
                return;
            }

            default:
                throw new VortexFormatException($"A distinct sketch of form {bytes[0]}.");
        }
    }

    /// <summary>Takes the sketch back to no value, its array of hashes kept for the next.</summary>
    internal void Clear()
    {
        _hashes ??= [];
        _exact = 0;
        _table = null;
        _set = 0;
        _dense = null;
        _held = (long)_hashes.Length * sizeof(ulong);
    }

    /// <summary>Every register's rank into <paramref name="ranks"/>, of <see cref="Registers"/> bytes, the empty ones zero.</summary>
    private void Ranks(Span<byte> ranks)
    {
        if (_dense is { } dense)
        {
            dense.CopyTo(ranks);
            return;
        }

        ranks.Clear();
        foreach (int entry in _table!)
        {
            if (entry != 0)
            {
                ranks[(entry >> 8) - 1] = (byte)entry;
            }
        }
    }

    private const byte ExactForm = 0;
    private const byte SparseForm = 1;
    private const byte DenseForm = 2;

    /// <summary>A varint of an encoded sketch cut short or overlong.</summary>
    private readonly struct Errors : IVarintErrors
    {
        public static ulong Truncated(int position) => throw new VortexFormatException($"A distinct sketch ends inside a varint at {position}.");

        public static ulong Malformed(int position, byte value) => throw new VortexFormatException($"A distinct sketch holds a varint too wide at {position}.");
    }

    /// <summary>Adds a register entry read back, <c>(index &lt;&lt; 8) | rank</c>, after <see cref="Registered"/>.</summary>
    internal void RaiseEntry(long entry) => Raise(checked((int)(entry >> 8)), (byte)entry);

    /// <summary>
    /// Every register raised to its fellow of <paramref name="ranks"/>, none past <see cref="MaxRank"/>, in a sketch that holds
    /// registers: a register's maximum where it holds them all, or will, <paramref name="ranks"/> setting more than its table
    /// takes; one set register at a time else, so that its form still depends on its content alone.
    /// </summary>
    private void RaiseTo(ReadOnlySpan<byte> ranks)
    {
        if (_dense is null && Registers - ranks.Count((byte)0) > SparseLimit)
        {
            Densify();
        }

        if (_dense is { } dense)
        {
            Greatest(dense, ranks);
            return;
        }

        for (int i = 0; i < Registers; i++)
        {
            if (ranks[i] != 0)
            {
                Raise(i, ranks[i]);
            }
        }
    }

    /// <summary>Moves the exact hashes into registers, once: a sketch read back in registers, before its entries.</summary>
    private void Registered()
    {
        if (_hashes is not { } hashes)
        {
            return;
        }

        int exact = _exact;
        _hashes = null;
        _exact = 0;
        _table = new int[FirstTable];
        _held += ((long)FirstTable * sizeof(int)) - ((long)hashes.Length * sizeof(ulong));
        for (int i = 0; i < exact; i++)
        {
            Set(hashes[i]);
        }
    }

    private void Set(ulong hash)
    {
        Raise((int)(hash >> (64 - Precision)), (byte)Rank(hash));
    }

    private void Raise(int index, byte rank)
    {
        if (_dense is { } dense)
        {
            if (rank > dense[index])
            {
                dense[index] = rank;
            }

            return;
        }

        int[] table = _table!;
        int mask = table.Length - 1;
        int key = index + 1;
        for (int slot = Slot(index, table.Length); ; slot = (slot + 1) & mask)
        {
            int entry = table[slot];
            if (entry == 0)
            {
                if (_set == SparseLimit)
                {
                    Densify();
                    Raise(index, rank);
                    return;
                }

                table[slot] = (key << 8) | rank;
                _set++;
                if (_set * 2 > table.Length)
                {
                    Grow();
                }

                return;
            }

            if (entry >> 8 == key)
            {
                if (rank > (byte)entry)
                {
                    table[slot] = (key << 8) | rank;
                }

                return;
            }
        }
    }

    /// <summary>The table slot an index starts its probe at: a multiplicative hash of the index's bits.</summary>
    private static int Slot(int index, int length) => (int)(((uint)index * 0x9E3779B1u) >> (32 - BitOperations.Log2((uint)length)));

    private void Grow()
    {
        int[] old = _table!;
        int[] table = new int[old.Length * 2];
        int mask = table.Length - 1;
        foreach (int entry in old)
        {
            if (entry == 0)
            {
                continue;
            }

            int slot = Slot((entry >> 8) - 1, table.Length);
            while (table[slot] != 0)
            {
                slot = (slot + 1) & mask;
            }

            table[slot] = entry;
        }

        _held += (long)(table.Length - old.Length) * sizeof(int);
        _table = table;
    }

    private void Densify()
    {
        byte[] dense = new byte[Registers];
        foreach (int entry in _table!)
        {
            if (entry != 0)
            {
                dense[(entry >> 8) - 1] = (byte)entry;
            }
        }

        _held += dense.Length - ((long)_table!.Length * sizeof(int));
        _dense = dense;
        _table = null;
        _set = 0;
    }
}
