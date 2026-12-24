// The transposition table is asserted LITERALLY, against the known values of the crate's
// `test_transpose_known_indices` - never against our own implementation. Writing
// `untranspose(x) = transpose(x)` survives a round-trip test written the same wrong way in both
// directions, and these known values are the only thing that catches it.
//
// The bit-packing kernel is checked against a naive bit-by-bit reference packer written from the
// layout definition rather than from the unpack kernel, so a shared misunderstanding of the
// iteration order cannot cancel out.
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Vorticity.Arrays.Decoders.Compressed;
using Xunit;

namespace Vorticity.Tests.Arrays.Decoders.Compressed;

public sealed class FastLanesTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 64)]
    [InlineData(16, 32)]
    [InlineData(32, 16)]
    [InlineData(48, 48)]
    [InlineData(64, 8)]
    [InlineData(128, 1)]
    [InlineData(1023, 1023)]
    public void TransposeMatchesTheCrateKnownValues(int index, int expected) =>
        Assert.Equal(expected, FastLanes.Transpose(index));

    [Fact]
    public void TransposeIsAPermutationOfTheBlock()
    {
        bool[] seen = new bool[FastLanes.BlockSize];
        for (int i = 0; i < FastLanes.BlockSize; i++)
        {
            int output = FastLanes.Transpose(i);
            Assert.InRange(output, 0, FastLanes.BlockSize - 1);
            Assert.False(seen[output], $"transpose produced duplicate index {output}");
            seen[output] = true;
        }

        Assert.DoesNotContain(false, seen);
    }

    [Fact]
    public void UntransposeIsTheInverseMappingAndNotASecondTranspose()
    {
        for (int i = 0; i < FastLanes.BlockSize; i++)
        {
            Assert.Equal(i, FastLanes.Untranspose(FastLanes.Transpose(i)));
        }

        // The one pair that makes the difference visible: if untranspose were a second transpose,
        // untranspose(64) would be 8 rather than 1.
        Assert.Equal(64, FastLanes.Transpose(1));
        Assert.Equal(8, FastLanes.Transpose(64));
        Assert.Equal(1, FastLanes.Untranspose(64));
    }

    [Fact]
    public void FlOrderIsItsOwnInverse()
    {
        ReadOnlySpan<byte> order = FastLanes.Order;
        for (int i = 0; i < order.Length; i++)
        {
            Assert.Equal(i, order[order[i]]);
        }
    }

    [Fact]
    public void TransposeBlockAndUntransposeBlockRoundTrip()
    {
        int[] input = new int[FastLanes.BlockSize];
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = i * 7;
        }

        int[] transposed = new int[FastLanes.BlockSize];
        int[] back = new int[FastLanes.BlockSize];
        FastLanes.TransposeBlock<int>(input, transposed);
        FastLanes.UntransposeBlock<int>(transposed, back);
        Assert.Equal(input, back);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    public void PackedIndexTableIsAPermutation(int elementBits)
    {
        ReadOnlySpan<int> table = FastLanes.PackedIndexTable(elementBits);
        Assert.Equal(FastLanes.BlockSize, table.Length);

        bool[] seen = new bool[FastLanes.BlockSize];
        for (int i = 0; i < table.Length; i++)
        {
            Assert.InRange(table[i], 0, FastLanes.BlockSize - 1);
            Assert.False(seen[table[i]]);
            seen[table[i]] = true;
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    public void PackedRowAndLaneTablesInvertTheIndexTable(int elementBits)
    {
        int lanes = FastLanes.BlockSize / elementBits;
        ReadOnlySpan<int> index = FastLanes.PackedIndexTable(elementBits);
        ReadOnlySpan<int> rows = FastLanes.PackedRowTable(elementBits);
        ReadOnlySpan<int> laneTable = FastLanes.PackedLaneTable(elementBits);

        for (int row = 0; row < elementBits; row++)
        {
            for (int lane = 0; lane < lanes; lane++)
            {
                int logical = index[(row * lanes) + lane];
                Assert.Equal(row, rows[logical]);
                Assert.Equal(lane, laneTable[logical]);
            }
        }
    }

    [Fact]
    public void UnpackRoundTripsEveryBitWidthForByte()
    {
        for (int width = 0; width <= 8; width++)
        {
            AssertRoundTrip<byte>(width, 8);
        }
    }

    [Fact]
    public void UnpackRoundTripsEveryBitWidthForUInt16()
    {
        for (int width = 0; width <= 16; width++)
        {
            AssertRoundTrip<ushort>(width, 16);
        }
    }

    [Fact]
    public void UnpackRoundTripsEveryBitWidthForUInt32()
    {
        for (int width = 0; width <= 32; width++)
        {
            AssertRoundTrip<uint>(width, 32);
        }
    }

    [Fact]
    public void UnpackRoundTripsEveryBitWidthForUInt64()
    {
        for (int width = 0; width <= 64; width++)
        {
            AssertRoundTrip<ulong>(width, 64);
        }
    }

    [Fact]
    public void GatheredRowsAreTheValuesPackedAtThemWhateverTheirShare()
    {
        foreach (int width in new[] { 1, 3, 7 })
        {
            AssertGatherRows<byte>(width);
        }

        foreach (int width in new[] { 1, 9, 15 })
        {
            AssertGatherRows<ushort>(width);
        }

        foreach (int width in new[] { 1, 12, 31 })
        {
            AssertGatherRows<uint>(width);
        }

        foreach (int width in new[] { 1, 12, 17, 63 })
        {
            AssertGatherRows<ulong>(width);
        }
    }

    private static void AssertGatherRows<T>(int bitWidth)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        const int blocks = 4;
        int elementBits = Unsafe.SizeOf<T>() * 8;
        int words = FastLanes.BlockSize / elementBits * bitWidth;
        T[] values = new T[blocks * FastLanes.BlockSize];
        T[] packed = new T[blocks * words];
        Random random = new Random(bitWidth * 131 + elementBits);
        ulong mask = bitWidth == 64 ? ulong.MaxValue : (1UL << bitWidth) - 1;
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = T.CreateTruncating((ulong)random.NextInt64() & mask);
        }

        for (int b = 0; b < blocks; b++)
        {
            FastLanes.PackBlock<T>(
                values.AsSpan(b * FastLanes.BlockSize, FastLanes.BlockSize), bitWidth, packed.AsSpan(b * words, words));
        }

        // Sparse rows read one by one; dense rows read out of their block unpacked whole; a block
        // dense, one skipped, one sparse, one whole; the dense rows out of order; rows shifted by
        // an offset into the first block; blocks a row under the share the vector kernels read whole,
        // at it, a row over it, and four times it; blocks a row short of all of theirs, which the scalar
        // loop does not read whole, and blocks wanted whole, which it does.
        int[] sparse = [3, 700, 1030, 2100, 4000];
        int[] dense = Rows(0, 4096, row => row % 3 != 0);
        int[] mixed = [.. Rows(0, 1024, row => row % 2 == 0), 2050, 2051, 2900, .. Rows(3072, 4096, _ => true)];
        int[] unordered = [.. dense];
        new Random(7).Shuffle(unordered);
        int[] shifted = Rows(0, 4096 - 100, row => row % 2 == 0);

        int[] turning = [.. Rows(0, 4096, row => row % 7 == 0 && row % 1024 / 7 < (row / 1024) switch
        {
            0 => FastLanes.WholeBlockRows - 1, 1 => FastLanes.WholeBlockRows, 2 => FastLanes.WholeBlockRows + 1, _ => 4 * FastLanes.WholeBlockRows,
        })];
        int[] full = Rows(0, 4096, row => row is not (500 or 2047));

        foreach ((int[] wanted, int offset) in new[] { (sparse, 0), (dense, 0), (mixed, 0), (unordered, 0), (shifted, 100), (turning, 0), (full, 0) })
        {
            T[] got = new T[wanted.Length];
            FastLanes.GatherRows<T>(packed, bitWidth, offset, wanted, got);
            for (int i = 0; i < wanted.Length; i++)
            {
                Assert.True(
                    values[wanted[i] + offset] == got[i],
                    $"{typeof(T).Name} at {bitWidth} bits, offset {offset}: row {wanted[i]} gathered {got[i]}, packed {values[wanted[i] + offset]}");
            }
        }
    }

    private static int[] Rows(int from, int to, Func<int, bool> keep)
    {
        System.Collections.Generic.List<int> rows = [];
        for (int row = from; row < to; row++)
        {
            if (keep(row))
            {
                rows.Add(row);
            }
        }

        return [.. rows];
    }

    [Fact]
    public void UnpackWithZeroBitWidthProducesZeros()
    {
        uint[] output = new uint[FastLanes.BlockSize];
        Array.Fill(output, 0xDEADBEEF);
        FastLanes.UnpackBlock<uint>(ReadOnlySpan<uint>.Empty, 0, output);
        Assert.All(output, v => Assert.Equal(0u, v));
    }

    [Fact]
    public void UnpackWithFullBitWidthCopiesThroughTheIndexTable()
    {
        // W == T is the "packs nothing" fast path: packed[LANES * row + lane] is the value.
        const int elementBits = 32;
        int lanes = FastLanes.BlockSize / elementBits;
        uint[] packed = new uint[lanes * elementBits];
        for (int i = 0; i < packed.Length; i++)
        {
            packed[i] = 0x8000_0000u | (uint)i;
        }

        uint[] output = new uint[FastLanes.BlockSize];
        FastLanes.UnpackBlock<uint>(packed, elementBits, output);

        ReadOnlySpan<int> index = FastLanes.PackedIndexTable(elementBits);
        for (int row = 0; row < elementBits; row++)
        {
            for (int lane = 0; lane < lanes; lane++)
            {
                Assert.Equal(packed[(lanes * row) + lane], output[index[(row * lanes) + lane]]);
            }
        }
    }

    [Fact]
    public void UnpackRejectsAWrongPackedLength()
    {
        uint[] packed = new uint[31 * 4];   // one word short of 32 lanes * 4 bits
        uint[] output = new uint[FastLanes.BlockSize];
        Assert.Throws<ArgumentException>(() => FastLanes.UnpackBlock<uint>(packed, 4, output));
    }

    [Fact]
    public void UnpackRejectsAWrongOutputLength()
    {
        uint[] packed = new uint[32 * 4];
        uint[] output = new uint[FastLanes.BlockSize - 1];
        Assert.Throws<ArgumentException>(() => FastLanes.UnpackBlock<uint>(packed, 4, output));
    }

    [Fact]
    public void UnpackRejectsABitWidthWiderThanTheElement()
    {
        uint[] packed = new uint[32 * 33];
        uint[] output = new uint[FastLanes.BlockSize];
        Assert.Throws<ArgumentOutOfRangeException>(
            () => FastLanes.UnpackBlock<uint>(packed, 33, output));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(255)]
    public void IndexTablesRejectAnUnsupportedElementWidth(int elementBits)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanes.PackedIndexTable(elementBits));
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanes.PackedRowTable(elementBits));
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanes.PackedLaneTable(elementBits));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1024)]
    public void TransposeRejectsAnIndexOutsideTheBlock(int index)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanes.Transpose(index));
        Assert.Throws<ArgumentOutOfRangeException>(() => FastLanes.Untranspose(index));
    }

    private static void AssertRoundTrip<T>(int bitWidth, int elementBits)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        T[] values = Sample<T>(bitWidth, elementBits);
        T[] packed = NaivePack(values, bitWidth, elementBits);
        T[] output = new T[FastLanes.BlockSize];
        FastLanes.UnpackBlock<T>(packed, bitWidth, output);

        for (int i = 0; i < FastLanes.BlockSize; i++)
        {
            Assert.True(
                values[i] == output[i],
                $"width {bitWidth} of {elementBits}: index {i} unpacked to {output[i]}, expected {values[i]}");
        }
    }

    // Deterministic pseudo-random values, already masked to the bit width so the round trip is
    // exact. xorshift rather than Random so the sequence is fixed by the source, not by a seed
    // whose algorithm may change between runtimes.
    private static T[] Sample<T>(int bitWidth, int elementBits)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        T[] values = new T[FastLanes.BlockSize];
        if (bitWidth == 0)
        {
            return values;
        }

        ulong mask = bitWidth == 64 ? ulong.MaxValue : (1UL << bitWidth) - 1;
        ulong state = 0x2545F4914F6CDD1DUL ^ ((ulong)elementBits << 32) ^ (ulong)bitWidth;
        for (int i = 0; i < values.Length; i++)
        {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;
            values[i] = T.CreateTruncating(state & mask);
        }

        return values;
    }

    // Independent reference: lane L's bit stream is the concatenation, LSB first, of the words
    // packed[LANES * w + L] for w in 0..W, and the value at index(row, lane) occupies bits
    // [row * W, (row + 1) * W) of it. Written bit by bit, so it shares no structure with the
    // kernel under test.
    private static T[] NaivePack<T>(T[] values, int bitWidth, int elementBits)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        int lanes = FastLanes.BlockSize / elementBits;
        T[] packed = new T[lanes * bitWidth];
        if (bitWidth == 0)
        {
            return packed;
        }

        ReadOnlySpan<byte> order = FastLanes.Order;
        for (int lane = 0; lane < lanes; lane++)
        {
            for (int row = 0; row < elementBits; row++)
            {
                int logical = (order[row / 8] * 16) + ((row % 8) * 128) + lane;
                ulong value = ulong.CreateTruncating(values[logical]);
                for (int bit = 0; bit < bitWidth; bit++)
                {
                    if (((value >> bit) & 1) == 0)
                    {
                        continue;
                    }

                    int position = (row * bitWidth) + bit;
                    int word = position / elementBits;
                    int offset = position % elementBits;
                    packed[(lanes * word) + lane] |= T.One << offset;
                }
            }
        }

        Assert.Equal(lanes * bitWidth, packed.Length);
        Assert.Equal(elementBits, Unsafe.SizeOf<T>() * 8);
        return packed;
    }
}
