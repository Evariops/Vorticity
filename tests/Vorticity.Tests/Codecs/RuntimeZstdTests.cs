// The zstd of the processes ManagedCompressions refuses, 32-bit ones: held in any process to the content it was given, and
// where ManagedCompressions runs, to what its codec reads, writes and answers.
using System;
using System.Buffers;
using System.Collections.Generic;
using ManagedCompressions.Zstd;
using Vorticity.Codecs;
using Xunit;

namespace Vorticity.Tests.Codecs;

public sealed class RuntimeZstdTests
{
    private static readonly int[] Lengths = [0, 1, 12, 100, 4_096, 131_072, 131_073, 400_000];

    /// <summary>
    /// Every frame one codec writes, at levels of each kind, declares its content's size, and both read it back: a file of
    /// either host is the other's.
    /// </summary>
    [Theory]
    [InlineData(-5)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(19)]
    public void AFrameOfEitherCodecIsReadByBoth(int level)
    {
        RuntimeZstdEncoder encoder = new RuntimeZstdEncoder(level);
        ZstdFrameEncoder library = new ZstdFrameEncoder(level);
        RuntimeZstdDecoder decoder = new RuntimeZstdDecoder();
        ZstdFrameDecoder read = new ZstdFrameDecoder();
        foreach (int length in Lengths)
        {
            byte[] content = CodecContent.Of(length, seed: length + level);
            byte[] room = new byte[ZstdFrameEncoder.GetMaxCompressedLength(length)];
            foreach (bool runtime in new[] { true, false })
            {
                int consumed;
                int written;
                OperationStatus status = runtime
                    ? encoder.Compress(content, room, out consumed, out written)
                    : library.Compress(content, room, out consumed, out written);
                Assert.Equal((OperationStatus.Done, length), (status, consumed));
                ReadOnlySpan<byte> frame = room.AsSpan(0, written);
                Assert.True(ZstdFrameDecoder.TryGetFrameContentSize(frame, out ulong declared));
                Assert.Equal((ulong)length, declared);

                byte[] back = new byte[length];
                Assert.Equal(OperationStatus.Done, decoder.Decompress(frame, back, default, out consumed, out int produced));
                Assert.Equal((written, length), (consumed, produced));
                Assert.True(content.AsSpan().SequenceEqual(back), $"length {length}, written by the runtime's: {runtime}");
                back.AsSpan().Clear();
                Assert.Equal(OperationStatus.Done, read.Decompress(frame, back, out consumed, out produced));
                Assert.Equal((written, length), (consumed, produced));
                Assert.True(content.AsSpan().SequenceEqual(back), $"length {length}, written by the runtime's: {runtime}");
            }
        }
    }

    /// <summary>A frame depends on its content alone, whatever the encoder compressed before, a refusal included.</summary>
    [Fact]
    public void AFrameIsTheSameWhateverWasCompressedBefore()
    {
        byte[] content = CodecContent.Of(200_000, seed: 1);
        byte[] room = new byte[ZstdFrameEncoder.GetMaxCompressedLength(content.Length)];
        RuntimeZstdEncoder encoder = new RuntimeZstdEncoder(3);
        Assert.Equal(OperationStatus.Done, encoder.Compress(content, room, out _, out int written));
        byte[] first = room.AsSpan(0, written).ToArray();
        Assert.Equal(OperationStatus.DestinationTooSmall, encoder.Compress(content, room.AsSpan(0, 100), out int consumed, out written));
        Assert.Equal((0, 0), (consumed, written));
        Assert.Equal(OperationStatus.DestinationTooSmall, encoder.Compress(content, default, out consumed, out written));
        Assert.Equal((0, 0), (consumed, written));
        Assert.Equal(OperationStatus.Done, encoder.Compress(content, room, out _, out written));
        Assert.True(first.AsSpan().SequenceEqual(room.AsSpan(0, written)));
    }

    /// <summary>One frame a call: what follows it is left, and its consumed bytes lead to the next.</summary>
    [Fact]
    public void AFrameIsReadAloneAndTheNextAfterIt()
    {
        byte[] first = CodecContent.Of(50_000, seed: 2);
        byte[] second = CodecContent.Of(300, seed: 3);
        byte[] one = Frame(first);
        byte[] two = Frame(second);
        byte[] both = [.. one, .. two];
        RuntimeZstdDecoder decoder = new RuntimeZstdDecoder();
        byte[] back = new byte[first.Length + second.Length];
        Assert.Equal(OperationStatus.Done, decoder.Decompress(both, back, default, out int consumed, out int written));
        Assert.Equal((one.Length, first.Length), (consumed, written));
        Assert.Equal(OperationStatus.Done, decoder.Decompress(both.AsSpan(consumed), back.AsSpan(written), default, out consumed, out written));
        Assert.Equal((two.Length, second.Length), (consumed, written));
        Assert.Equal([.. first, .. second], back);
    }

    /// <summary>The start of a frame, of any length up to more than it holds, is its content's.</summary>
    [Fact]
    public void AFramesStartIsItsContents()
    {
        byte[] content = CodecContent.Of(300_000, seed: 4);
        byte[] frame = Frame(content);
        RuntimeZstdDecoder decoder = new RuntimeZstdDecoder();
        foreach (int length in new[] { 0, 1, 1_000, 131_072, 131_073, 299_999, 300_000, 300_001 })
        {
            byte[] start = new byte[length];
            Assert.Equal(OperationStatus.Done, decoder.DecompressPrefix(frame, start, default, out int written));
            Assert.Equal(Math.Min(length, content.Length), written);
            Assert.True(content.AsSpan(0, written).SequenceEqual(start.AsSpan(0, written)), $"start of {length}");
        }

        Assert.Equal(OperationStatus.NeedMoreData, decoder.DecompressPrefix(frame.AsSpan(0, frame.Length / 2), new byte[content.Length], default, out int none));
        Assert.Equal(0, none);
    }

    /// <summary>
    /// A frame of a dictionary, raw content or one of zstd's own format, is read with it by either codec, frame after frame
    /// and dictionary after dictionary, and refused without it.
    /// </summary>
    [Fact]
    public void AFrameOfADictionaryIsReadWithIt()
    {
        byte[] content = CodecContent.Of(3_000, seed: 5);
        byte[][] dictionaries = [CodecContent.Of(2_000, seed: 5), Trained(), CodecContent.Of(9_000, seed: 6)];
        RuntimeZstdDecoder decoder = new RuntimeZstdDecoder();
        ZstdFrameDecoder library = new ZstdFrameDecoder();
        for (int round = 0; round < 2; round++)
        {
            foreach (byte[] dictionary in dictionaries)
            {
                byte[] frame = TestFrames.Of(content, dictionary);
                for (int again = 0; again < 2; again++)
                {
                    byte[] back = new byte[content.Length];
                    Assert.Equal(OperationStatus.Done, decoder.Decompress(frame, back, dictionary, out int consumed, out int written));
                    Assert.Equal((frame.Length, content.Length), (consumed, written));
                    Assert.Equal(content, back);
                    byte[] start = new byte[500];
                    Assert.Equal(OperationStatus.Done, decoder.DecompressPrefix(frame, start, dictionary, out written));
                    Assert.Equal(content[..500], start);
                    back.AsSpan().Clear();
                    Assert.Equal(OperationStatus.Done, library.Decompress(frame, back, dictionary, out _, out _));
                    Assert.Equal(content, back);
                }

                Assert.NotEqual(OperationStatus.Done, decoder.Decompress(frame, new byte[content.Length], default, out _, out _));
            }
        }
    }

    /// <summary>
    /// What is no frame, or one cut short, or one whose content does not fit, is refused with counts of 0, and the decoder
    /// reads the next frame; where ManagedCompressions runs, with its status.
    /// </summary>
    [Fact]
    public void ARefusalAnswersAsTheManagedCodecDoesAndLeavesTheDecoderWhole()
    {
        byte[] content = CodecContent.Of(200_000, seed: 7);
        byte[] frame = Frame(content);
        byte[] skippable = [0x50, 0x2A, 0x4D, 0x18, 3, 0, 0, 0, 9, 9, 9];
        byte[] badMagic = [.. frame];
        badMagic[0] ^= 1;
        byte[] badDictionary = new byte[200];
        ((ReadOnlySpan<byte>)[0x37, 0xA4, 0x30, 0xEC]).CopyTo(badDictionary);
        List<(string What, byte[] Source, int Room, byte[] Dictionary, OperationStatus Status)> cases =
        [
            ("nothing", [], 10, [], OperationStatus.NeedMoreData),
            ("half a frame", frame[..(frame.Length / 2)], content.Length, [], OperationStatus.NeedMoreData),
            ("all but a byte", frame[..^1], content.Length, [], OperationStatus.NeedMoreData),
            ("a room short of a byte", frame, content.Length - 1, [], OperationStatus.DestinationTooSmall),
            ("no room", frame, 0, [], OperationStatus.DestinationTooSmall),
            ("no magic", badMagic, content.Length, [], OperationStatus.InvalidData),
            ("a dictionary of no table", frame, content.Length, badDictionary, OperationStatus.InvalidData),
            ("an empty frame in no room", Frame([]), 0, [], OperationStatus.Done),
            ("a skippable frame", skippable, 10, [], OperationStatus.Done),
        ];
        RuntimeZstdDecoder decoder = new RuntimeZstdDecoder();
        foreach ((string what, byte[] source, int room, byte[] dictionary, OperationStatus expected) in cases)
        {
            OperationStatus status = decoder.Decompress(source, new byte[room], dictionary, out int consumed, out int written);
            Assert.True(expected == status, $"{what}: {status}");
            Assert.True((status == OperationStatus.Done ? source.Length : 0, 0) == (consumed, written), what);
            if (ManagedCodecs.Run)
            {
                Assert.True(expected == new ZstdDecompressor().Decompress(source, new byte[room], dictionary, out _, out _), $"{what}, managed");
            }

            byte[] back = new byte[content.Length];
            Assert.Equal(OperationStatus.Done, decoder.Decompress(frame, back, default, out _, out _));
            Assert.True(content.AsSpan().SequenceEqual(back), what);
        }
    }

    /// <summary>A frame changed at random is refused or read, never past its room, and both codecs agree on which, and on the content.</summary>
    [Fact]
    public void AFrameChangedAtRandomIsReadAlikeByBoth()
    {
        Random random = new Random(41);
        RuntimeZstdDecoder decoder = new RuntimeZstdDecoder();
        ZstdFrameDecoder library = new ZstdFrameDecoder();
        for (int trial = 0; trial < 1_500; trial++)
        {
            byte[] content = CodecContent.Of(random.Next(1, 4_000), seed: trial);
            byte[] frame = Frame(content);
            for (int change = random.Next(1, 4); change > 0; change--)
            {
                frame[random.Next(frame.Length)] ^= (byte)(1 << random.Next(8));
            }

            byte[] one = new byte[content.Length];
            byte[] other = new byte[content.Length];
            OperationStatus status = decoder.Decompress(frame, one, default, out int consumed, out int written);
            OperationStatus expected = library.Decompress(frame, other, out int read, out int produced);
            Assert.True((status == OperationStatus.Done) == (expected == OperationStatus.Done), $"trial {trial}: {status}, {expected}");
            Assert.Equal((read, produced), (consumed, written));
            Assert.True(one.AsSpan(0, written).SequenceEqual(other.AsSpan(0, produced)), $"trial {trial}");
        }
    }

    private static byte[] Frame(byte[] content) => TestFrames.Of(content, []);

    // A dictionary of zstd's own format, trained on records alike.
    private static byte[] Trained()
    {
        const int Records = 300;
        const int Bytes = 600;
        byte[] samples = new byte[Records * Bytes];
        int[] lengths = new int[Records];
        for (int i = 0; i < Records; i++)
        {
            CodecContent.Of(Bytes, seed: i).CopyTo(samples.AsSpan(i * Bytes));
            lengths[i] = Bytes;
        }

        return System.IO.Compression.ZstandardDictionary.Train(samples, lengths, 4_096);
    }
}
