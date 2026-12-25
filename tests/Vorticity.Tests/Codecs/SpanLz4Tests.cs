// The LZ4 blocks of the processes ManagedCompressions refuses, 32-bit ones: held in any process to the content they were
// given, and where ManagedCompressions runs, to what its codec reads and refuses.
using System;
using ManagedCompressions.Lz4;
using Vorticity.Codecs;
using Xunit;

namespace Vorticity.Tests.Codecs;

public sealed class SpanLz4Tests
{
    private static readonly int[] Lengths = [0, 1, 5, 11, 12, 13, 14, 19, 20, 270, 4_096, 65_535, 65_536, 65_537, 200_000];

    /// <summary>A block either codec writes, both read back to its content; both keep to the bound and shrink what repeats.</summary>
    [Fact]
    public void ABlockOfEitherCodecIsReadByBoth()
    {
        foreach (int length in Lengths)
        {
            byte[][] contents = [CodecContent.Of(length, seed: length), new byte[length], Noise(length)];
            foreach (byte[] content in contents)
            {
                byte[] room = new byte[Lz4Blocks.MaxCompressedLength(length)];
                int written = SpanLz4.Compress(content, room);
                AssertRead(content, room.AsSpan(0, written));
                AssertRead(content, room.AsSpan(0, Lz4Blocks.Compress(content, room)));
            }

            if (length >= 4_096)
            {
                byte[] room = new byte[Lz4Blocks.MaxCompressedLength(length)];
                Assert.True(SpanLz4.Compress(contents[1], room) < length / 100, $"{length} zeros");
            }
        }
    }

    /// <summary>A match longer than its distance repeats the bytes before it, at every distance a vector's copy could get wrong.</summary>
    [Fact]
    public void AMatchOverItselfRepeatsItsBytes()
    {
        for (int period = 1; period <= 40; period++)
        {
            byte[] content = new byte[1_000];
            for (int i = 0; i < content.Length; i++)
            {
                content[i] = (byte)(i % period);
            }

            byte[] room = new byte[Lz4Blocks.MaxCompressedLength(content.Length)];
            int written = SpanLz4.Compress(content, room);
            Assert.True(written < 100, $"period {period}: {written} bytes");
            AssertRead(content, room.AsSpan(0, written));
        }
    }

    /// <summary>What is no block, or one of more than its room, is refused.</summary>
    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x35, 0x61, 0x62, 0x63, 0x00, 0x00, 0x00 })] // a distance of 0
    [InlineData(new byte[] { 0x35, 0x61, 0x62, 0x63, 0x04, 0x00, 0x00 })] // a distance before the start
    [InlineData(new byte[] { 0x35, 0x61, 0x62 })] // literals cut short
    [InlineData(new byte[] { 0x35, 0x61, 0x62, 0x63, 0x03 })] // a distance cut short
    [InlineData(new byte[] { 0x35, 0x61, 0x62, 0x63, 0x03, 0x00 })] // no last literals
    [InlineData(new byte[] { 0x3F, 0x61, 0x62, 0x63, 0x03, 0x00, 0xFF })] // a length cut short
    [InlineData(new byte[] { 0xF0, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 })] // more literals than there is room for
    [InlineData(new byte[] { 0x3F, 0x61, 0x62, 0x63, 0x03, 0x00, 0xFF, 0xFF, 0x00, 0x00 })] // a match of more than there is room for
    public void ACorruptBlockIsRefused(byte[] block)
    {
        Assert.False(SpanLz4.TryDecompress(block, new byte[12], out int written));
        Assert.Equal(0, written);
    }

    /// <summary>A block changed at random is refused or read, never past its room, and as ManagedCompressions reads it when both do.</summary>
    [Fact]
    public void ABlockChangedAtRandomIsReadAlikeOrRefused()
    {
        Random random = new Random(43);
        int both = 0;
        for (int trial = 0; trial < 3_000; trial++)
        {
            byte[] content = CodecContent.Of(random.Next(1, 3_000), seed: trial);
            byte[] room = new byte[Lz4Blocks.MaxCompressedLength(content.Length)];
            byte[] block = room.AsSpan(0, SpanLz4.Compress(content, room)).ToArray();
            for (int change = random.Next(1, 4); change > 0; change--)
            {
                block[random.Next(block.Length)] ^= (byte)(1 << random.Next(8));
            }

            byte[] one = new byte[content.Length];
            byte[] other = new byte[content.Length];
            bool read = SpanLz4.TryDecompress(block, one, out int written);
            if (Lz4Blocks.TryDecompress(block, other, out int expected))
            {
                Assert.True(read, $"trial {trial}");
                Assert.True(one.AsSpan(0, written).SequenceEqual(other.AsSpan(0, expected)), $"trial {trial}");
                both++;
            }
        }

        Assert.True(both > 100, $"{both} changed blocks read by both");
    }

    private static void AssertRead(byte[] content, ReadOnlySpan<byte> block)
    {
        byte[] back = new byte[content.Length];
        Assert.True(SpanLz4.TryDecompress(block, back, out int written));
        Assert.Equal(content.Length, written);
        Assert.True(content.AsSpan().SequenceEqual(back), $"length {content.Length}");
        if (content.Length > 0)
        {
            Assert.False(SpanLz4.TryDecompress(block, new byte[content.Length - 1], out _));
        }

        if (ManagedCodecs.Run)
        {
            back.AsSpan().Clear();
            Assert.True(Lz4Block.TryDecompress(block, back, out written), $"length {content.Length}, managed");
            Assert.True(written == content.Length && content.AsSpan().SequenceEqual(back), $"length {content.Length}, managed");
        }
    }

    private static byte[] Noise(int length)
    {
        byte[] noise = new byte[length];
        new Random(length).NextBytes(noise);
        return noise;
    }
}
