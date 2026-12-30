using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Indexes;

namespace Vorticity.Aggregating;

/// <summary>
/// An approximate distinct count per group, over a fixed-seed XXH3-64 of each value's bytes: a group's distinct hashes, in
/// the order they came, while a sketch would keep them exactly, then the registers of a <see cref="CardinalitySketch"/>.
/// </summary>
internal abstract class CardinalitySlot() : SketchSlot<CardinalitySketch, ulong, long>(FirstHashes, CardinalitySketch.ExactLimit)
{
    /// <summary>The distinct hashes a group keeps in line, before a cell of twice as many.</summary>
    private const int FirstHashes = 4;

    private protected override CardinalitySketch New() => new CardinalitySketch();

    private protected override CardinalitySketch Read(ref SpillReader reader) => CardinalitySketch.Read(ref reader);

    /// <inheritdoc/>
    private protected override CardinalitySketch Decoded(ReadOnlySpan<byte> encoded)
    {
        CardinalitySketch sketch = new CardinalitySketch();
        sketch.MergeEncoded(encoded);
        return sketch;
    }

    private protected override void AddFirsts(CardinalitySketch sketch, ReadOnlySpan<ulong> firsts) => sketch.AddDistinct(firsts);

    private protected override void AddFirst(int group, ulong first) => Add(group, first);

    /// <summary>The hashes ascending, as an exact sketch keeps them, with no sketch made.</summary>
    private protected override void EncodeFirsts(ReadOnlySpan<ulong> firsts, ref CardinalitySketch? scratch, IBufferWriter<byte> into)
    {
        Span<ulong> sorted = stackalloc ulong[CardinalitySketch.ExactLimit];
        sorted = sorted[..firsts.Length];
        firsts.CopyTo(sorted);
        sorted.Sort();
        into.Advance(CardinalitySketch.EncodeExact(sorted, into.GetSpan(CardinalitySketch.ExactBytes(sorted.Length))));
    }

    /// <summary>The hashes of a sketch that keeps them exactly, which the group may keep as well: a table of sketches of few values makes none.</summary>
    private protected override bool TryAddEncoded(int group, ReadOnlySpan<byte> encoded)
    {
        if (!CardinalitySketch.TryReadExact(encoded, out ReadOnlySpan<byte> hashes))
        {
            return false;
        }

        for (; !hashes.IsEmpty; hashes = hashes[sizeof(ulong)..])
        {
            Add(group, BinaryPrimitives.ReadUInt64LittleEndian(hashes));
        }

        return true;
    }

    /// <summary>Adds a value's hash to a group's: among those it keeps while it may keep one more, else to its sketch, counting what it grows by.</summary>
    private protected void Add(int group, ulong hash)
    {
        ref byte count = ref Counts[group];
        int held = count;
        if (held <= FirstHashes)
        {
            Span<ulong> firsts = Firsts.Slice(group * FirstHashes, FirstHashes);
            for (int k = 0; k < held; k++)
            {
                if (firsts[k] == hash)
                {
                    return;
                }
            }

            if (held < FirstHashes)
            {
                firsts[held] = hash;
                count = (byte)(held + 1);
                return;
            }
        }
        else if (held != InSketch && FirstsOf(group).Contains(hash))
        {
            return;
        }

        if (TryKeep(group, hash))
        {
            return;
        }

        CardinalitySketch sketch = Sketch(group);
        long before = sketch.Bytes;
        sketch.Add(hash);
        if (sketch.Bytes != before)
        {
            Grew(sketch, sketch.Bytes - before);

            // A value met again changes nothing: it may be told in the middle of a batch, which then begins again.
            Weigh();
        }
    }

    /// <summary>Adds values' hashes to one group's: one at a time until its sketch holds every register, then all at once.</summary>
    private protected void AddAll(int group, ReadOnlySpan<ulong> hashes)
    {
        int at = 0;
        while (at < hashes.Length)
        {
            if (Held(group) is { IsDense: true } sketch)
            {
                sketch.RaiseAll(hashes[at..]);
                return;
            }

            Add(group, hashes[at++]);
        }
    }

    /// <summary>Adds the hash of each of a few rows to its group's: <paramref name="groups"/> beside <paramref name="hashes"/>.</summary>
    private protected void AddEach(ReadOnlySpan<int> groups, ReadOnlySpan<ulong> hashes)
    {
        for (int i = 0; i < hashes.Length; i++)
        {
            int group = groups[i];
            if (Counts[group] == InSketch && Held(group) is { IsDense: true } sketch)
            {
                sketch.RaiseAll(hashes.Slice(i, 1));
                continue;
            }

            Add(group, hashes[i]);
        }
    }

    internal override long Result(int group) => Held(group) is { } sketch ? sketch.Estimate() : FirstsOf(group).Length;

    /// <summary>The hash every distinct count takes of a value's bytes: XXH3-64 of seed 0, the same in every process.</summary>
    internal static ulong Hash(ReadOnlySpan<byte> value) => XxHash3.HashToUInt64(value);
}

/// <summary>
/// XXH3-64 of seed 0 over a value of 1, 2, 4, 8 or 16 bytes, bit for bit <see cref="XxHash3.HashToUInt64(ReadOnlySpan{byte}, long)"/>,
/// worked out inline: the library's general entry, its length dispatched and its secret read at each call, took a
/// value 10 to 20 ns where a value of these lengths is a few multiplications.
/// </summary>
/// <remarks>
/// XXH3's short inputs (xxhash.h, <c>XXH3_len_1to3_64b</c>, <c>XXH3_len_4to8_64b</c>, <c>XXH3_len_9to16_64b</c>) over its
/// default secret, whose first 56 bytes the constants below are folded from. Checked once against the library over every
/// length it serves: a disagreement leaves every value to the library.
/// </remarks>
internal static class ShortHash
{
    private const ulong Prime64Second = 0xC2B2AE3D27D4EB4FUL;
    private const ulong Prime64Third = 0x165667B19E3779F9UL;
    private const ulong PrimeMx1 = 0x165667919E3779F9UL;
    private const ulong PrimeMx2 = 0x9FB21C651E98DF25UL;

    // The bit flips of XXH3's short inputs at seed 0: secret words xor'd.
    private static readonly ulong Flip1To3 = Le32(Secret, 0) ^ Le32(Secret, 4);
    private static readonly ulong Flip4To8 = Le64(Secret, 8) ^ Le64(Secret, 16);
    private static readonly ulong FlipLow = Le64(Secret, 24) ^ Le64(Secret, 32);
    private static readonly ulong FlipHigh = Le64(Secret, 40) ^ Le64(Secret, 48);

    /// <summary>Whether the folds agree with the library: the inline hashes serve only then.</summary>
    internal static readonly bool Agrees = Check();

    /// <summary>The first 56 bytes of XXH3's default secret.</summary>
    private static ReadOnlySpan<byte> Secret =>
    [
        0xb8, 0xfe, 0x6c, 0x39, 0x23, 0xa4, 0x4b, 0xbe, 0x7c, 0x01, 0x81, 0x2c, 0xf7, 0x21, 0xad, 0x1c,
        0xde, 0xd4, 0x6d, 0xe9, 0x83, 0x90, 0x97, 0xdb, 0x72, 0x40, 0xa4, 0xa4, 0xb7, 0xb3, 0x67, 0x1f,
        0xcb, 0x79, 0xe6, 0x4e, 0xcc, 0xc0, 0xe5, 0x78, 0x82, 0x5a, 0xd0, 0x7d, 0xcc, 0xff, 0x72, 0x21,
        0xb8, 0x08, 0x46, 0x74, 0xf7, 0x43, 0x24, 0x8e,
    ];

    /// <summary>A value of 1 to 3 bytes: its first, middle and last byte, and its length.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Of1To3(byte first, byte middle, byte last, int length)
    {
        uint combined = ((uint)first << 16) | ((uint)middle << 24) | last | ((uint)length << 8);
        return Avalanche64(combined ^ Flip1To3);
    }

    /// <summary>A value of 4 to 8 bytes: its first four bytes and its last four, little-endian, and its length.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Of4To8(uint first, uint last, int length)
    {
        ulong keyed = (last + ((ulong)first << 32)) ^ Flip4To8;
        keyed ^= BitOperations.RotateLeft(keyed, 49) ^ BitOperations.RotateLeft(keyed, 24);
        keyed *= PrimeMx2;
        keyed ^= (keyed >> 35) + (ulong)length;
        keyed *= PrimeMx2;
        return keyed ^ (keyed >> 28);
    }

    /// <summary>A value of 16 bytes: its two words, little-endian.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Of16(ulong low, ulong high)
    {
        low ^= FlipLow;
        high ^= FlipHigh;
        ulong product = Math.BigMul(low, high, out ulong lowHalf) ^ lowHalf;
        ulong accumulated = 16 + BinaryPrimitives.ReverseEndianness(low) + high + product;
        accumulated ^= accumulated >> 37;
        accumulated *= PrimeMx1;
        return accumulated ^ (accumulated >> 32);
    }

    /// <summary>The hash of an 8-byte value, as its bytes little-endian.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Of8(ulong value) => Of4To8((uint)value, (uint)(value >> 32), 8);

    /// <summary>The hash of a 4-byte value, as its bytes little-endian.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Of4(uint value) => Of4To8(value, value, 4);

    /// <summary>The hash of a 2-byte value, as its bytes little-endian.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Of2(ushort value) => Of1To3((byte)value, (byte)(value >> 8), (byte)(value >> 8), 2);

    /// <summary>The hash of a 1-byte value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Of1(byte value) => Of1To3(value, value, value, 1);

    private static ulong Avalanche64(ulong hash)
    {
        hash ^= hash >> 33;
        hash *= Prime64Second;
        hash ^= hash >> 29;
        hash *= Prime64Third;
        return hash ^ (hash >> 32);
    }

    private static ulong Le32(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);

    private static ulong Le64(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[at..]);

    /// <summary>The inline hashes against the library's over values of every length they serve.</summary>
    private static bool Check()
    {
        Span<byte> bytes = stackalloc byte[16];
        ulong state = 0x9E3779B97F4A7C15UL;
        for (int round = 0; round < 64; round++)
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                state = (state ^ (state >> 31)) * 0xBF58476D1CE4E5B9UL;
                bytes[i] = (byte)(state >> 56);
            }

            if (Of1(bytes[0]) != XxHash3.HashToUInt64(bytes[..1])
                || Of2(BinaryPrimitives.ReadUInt16LittleEndian(bytes)) != XxHash3.HashToUInt64(bytes[..2])
                || Of4(BinaryPrimitives.ReadUInt32LittleEndian(bytes)) != XxHash3.HashToUInt64(bytes[..4])
                || Of8(BinaryPrimitives.ReadUInt64LittleEndian(bytes)) != XxHash3.HashToUInt64(bytes[..8])
                || Of16(BinaryPrimitives.ReadUInt64LittleEndian(bytes), BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..])) != XxHash3.HashToUInt64(bytes))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>An approximate distinct count of a column of fixed-width values: numbers, decimals, uuids.</summary>
/// <typeparam name="TValue">The column's storage type.</typeparam>
internal sealed class FixedCardinalitySlot<TValue>(StorageKind kind) : CardinalitySlot
    where TValue : unmanaged
{
    private ScratchBlock<TValue> _values;
    private MaskCache _rows;

    /// <summary>The sketches, then the values widened and the masks joined, back to the pool.</summary>
    internal override void Release()
    {
        base.Release();
        Scratch.Return(ref _values);
        _rows.Release();
    }

    internal override void StepRange(in BatchInput input, int start, int end, int group) => Step(input, start, end, default, group);

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups) => Step(input, input.Start, input.End, groups, group: 0);

    /// <summary>
    /// The selected rows of [<paramref name="start"/>, <paramref name="end"/>) into their groups' sketches, or, of no
    /// <paramref name="groups"/>, into <paramref name="group"/>'s: a word of the mask at a time, its rows hashed together
    /// where half of them or more are taken, one by one where fewer are.
    /// </summary>
    [SkipLocalsInit]
    private void Step(in BatchInput input, int start, int end, ReadOnlySpan<int> groups, int group)
    {
        ReadOnlySpan<TValue> values = FixedReader.Values(input.Arena, input.Node, kind, ref _values, out ReadOnlySpan<ulong> valid);
        ReadOnlySpan<ulong> mask = _rows.And(input, input.Selection, valid);
        Span<ulong> hashes = stackalloc ulong[64];
        Span<TValue> normal = stackalloc TValue[Normalizes ? 64 : 0];
        Span<int> into = stackalloc int[64];
        for (int first = start; first < end; first = (first | 63) + 1)
        {
            int past = Math.Min(end, (first | 63) + 1);
            int count = past - first;
            ulong every = ulong.MaxValue >> (64 - count);
            int word = first >> 6;
            ulong taken = mask.IsEmpty ? every : word < mask.Length ? (mask[word] >> (first & 63)) & every : 0;
            if (taken == 0)
            {
                continue;
            }

            int kept = BitOperations.PopCount(taken);
            if (2 * kept < count)
            {
                for (; taken != 0; taken &= taken - 1)
                {
                    int row = first + BitOperations.TrailingZeroCount(taken);
                    Add(groups.IsEmpty ? group : groups[row], HashOf(values[row]));
                }

                continue;
            }

            scoped ReadOnlySpan<TValue> block = values.Slice(first, count);
            if (Normalizes)
            {
                for (int i = 0; i < block.Length; i++)
                {
                    normal[i] = Normal(block[i]);
                }

                block = normal[..count];
            }

            XxHash3Fixed.HashRows(MemoryMarshal.AsBytes(block), Unsafe.SizeOf<TValue>(), 0, count, hashes);
            scoped ReadOnlySpan<int> rowGroups = groups.IsEmpty ? default : groups.Slice(first, count);
            if (taken != every)
            {
                int next = 0;
                for (; taken != 0; taken &= taken - 1)
                {
                    int i = BitOperations.TrailingZeroCount(taken);
                    hashes[next] = hashes[i];
                    if (!rowGroups.IsEmpty)
                    {
                        into[next] = rowGroups[i];
                    }

                    next++;
                }

                rowGroups = rowGroups.IsEmpty ? default : into[..kept];
            }

            if (rowGroups.IsEmpty)
            {
                AddAll(group, hashes[..kept]);
            }
            else
            {
                AddEach(rowGroups, hashes[..kept]);
            }
        }
    }

    /// <summary>Whether values of the type take another's bits before they are hashed: a float's.</summary>
    private static bool Normalizes => typeof(TValue) == typeof(double) || typeof(TValue) == typeof(float) || typeof(TValue) == typeof(Half);

    /// <summary>The value, a float's zeros and NaNs each made one value, as the exact distinct count takes them equal.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TValue Normal(TValue value)
    {
        if (typeof(TValue) == typeof(double))
        {
            double d = FloatKey.Normal(Unsafe.As<TValue, double>(ref value));
            value = Unsafe.As<double, TValue>(ref d);
        }
        else if (typeof(TValue) == typeof(float))
        {
            float f = FloatKey.Normal(Unsafe.As<TValue, float>(ref value));
            value = Unsafe.As<float, TValue>(ref f);
        }
        else if (typeof(TValue) == typeof(Half))
        {
            Half h = FloatKey.Normal(Unsafe.As<TValue, Half>(ref value));
            value = Unsafe.As<Half, TValue>(ref h);
        }

        return value;
    }

    /// <summary>A value's hash, of its <see cref="Normal"/> value's bytes.</summary>
    private static ulong HashOf(TValue value)
    {
        value = Normal(value);

        // The value's bytes as they lie, little-endian: XXH3 of its length worked out inline (ShortHash).
        if (BitConverter.IsLittleEndian && ShortHash.Agrees)
        {
            switch (Unsafe.SizeOf<TValue>())
            {
                case 8:
                    return ShortHash.Of8(Unsafe.As<TValue, ulong>(ref value));
                case 4:
                    return ShortHash.Of4(Unsafe.As<TValue, uint>(ref value));
                case 2:
                    return ShortHash.Of2(Unsafe.As<TValue, ushort>(ref value));
                case 1:
                    return ShortHash.Of1(Unsafe.As<TValue, byte>(ref value));
                case 16:
                    return ShortHash.Of16(Unsafe.As<TValue, ulong>(ref value), Unsafe.Add(ref Unsafe.As<TValue, ulong>(ref value), 1));
            }
        }

        return Hash(MemoryMarshal.AsBytes(new ReadOnlySpan<TValue>(ref value)));
    }
}

/// <summary>An approximate distinct count of a text or binary column, each value hashed as its bytes.</summary>
internal sealed class BytesCardinalitySlot : CardinalitySlot
{
    private MaskCache _rows;
    private SeenPairs _seen;
    private CodeSet _distinct;

    // A batch's dictionary entries hashed at their first row: each code's hash, and the batch it was hashed in.
    private ScratchBlock<ulong> _hashes;
    private ScratchBlock<int> _hashedIn;
    private int _batch;

    /// <summary>The sketches, then the masks joined, the codes met and the entries' hashes, back to the pool.</summary>
    internal override void Release()
    {
        base.Release();
        _rows.Release();
        _seen.Release();
        _distinct.Release();
        Scratch.Return(ref _hashes);
        Scratch.Return(ref _hashedIn);
    }

    internal override void StepRange(in BatchInput input, int start, int end, int group)
    {
        Sink sink = new Sink(this);
        BytesWalk.Range(ref sink, input, start, end, group, ref _rows, ref _distinct);
    }

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups)
    {
        if (EncodedForms.EncodingOf(input.Arena, input.Node) == ColumnEncoding.Dictionary)
        {
            StepCodes(input, groups);
            return;
        }

        Sink sink = new Sink(this);
        BytesWalk.Rows(ref sink, input, groups, ref _rows, ref _seen);
    }

    /// <summary>
    /// The rows of a dictionary's text into their groups' sketches, each entry hashed once a batch, at its first row: each
    /// row hashed its entry's bytes again, 54 ms for 4M rows of a thousand texts over 64 groups.
    /// </summary>
    private void StepCodes(in BatchInput input, ReadOnlySpan<int> groups)
    {
        CanonicalArena arena = input.Arena;
        int entries = EncodedForms.Dictionary(arena, input.Node, out ReadOnlySpan<uint> codes);
        BytesBlock dictionary = BytesBlock.Canonical(arena, entries, out ReadOnlySpan<ulong> valid);

        // A batch's number marks the entries it hashed, so that no table is cleared between batches.
        if (_hashedIn.Length < dictionary.Length)
        {
            Scratch.Grow(ref _hashes, dictionary.Length);
            Scratch.Grow(ref _hashedIn, dictionary.Length);
            _batch = 0;
        }
        else if (_batch == int.MaxValue)
        {
            _hashedIn.Clear();
            _batch = 0;
        }

        int batch = ++_batch;
        Span<ulong> hashes = _hashes.AsSpan();
        Span<int> hashedIn = _hashedIn.AsSpan();
        RowCursor rows = new RowCursor(_rows.And(input, input.Selection, ArenaWords.Validity(arena, input.Node)), input.Start, input.End);
        while (rows.Next(out int row))
        {
            int code = (int)codes[row];
            if (!StorageValues.IsValid(valid, code))
            {
                continue;
            }

            if (hashedIn[code] != batch)
            {
                hashes[code] = Hash(dictionary[code]);
                hashedIn[code] = batch;
            }

            Add(groups[row], hashes[code]);
        }
    }

    private readonly struct Sink(BytesCardinalitySlot slot) : IIdempotentBytesSink
    {
        public void Take(int group, ReadOnlySpan<byte> value) => slot.Add(group, Hash(value));
    }
}
