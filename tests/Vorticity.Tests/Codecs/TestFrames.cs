using System;
using System.Buffers;
using System.IO.Compression;
using ManagedCompressions.Zstd;
using Vorticity.Codecs;
using Xunit;

namespace Vorticity.Tests.Codecs;

/// <summary>Zstd frames for the tests, of a dictionary or of none, compressed by ManagedCompressions where it runs and by the runtime elsewhere.</summary>
internal static class TestFrames
{
    /// <summary>The frame of <paramref name="content"/> with <paramref name="dictionary"/>, empty for none, its content's size in its header.</summary>
    internal static byte[] Of(ReadOnlySpan<byte> content, byte[] dictionary)
    {
        byte[] room = new byte[ZstdCompressor.GetMaxCompressedLength(content.Length)];
        int written;
        if (ManagedCodecs.Run)
        {
            Assert.Equal(OperationStatus.Done, new ZstdCompressor(ZstdCompressor.DefaultLevel, dictionary).Compress(content, room, out _, out written));
        }
        else if (dictionary.Length == 0)
        {
            Assert.True(ZstandardEncoder.TryCompress(content, room, out written));
        }
        else
        {
            using ZstandardDictionary loaded = ZstandardDictionary.Create(dictionary);
            Assert.True(ZstandardEncoder.TryCompress(content, room, out written, loaded, windowLog2: 0));
        }

        return room.AsSpan(0, written).ToArray();
    }
}
