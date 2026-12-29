using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Writing;

/// <summary>What a pipe over a file rents to hold its bytes until they are flushed, and what it writes of them.</summary>
public sealed class FilePipeWriterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ALoanEndsNoSegment()
    {
        string directory = TestScratch.Create("vorticity-pipe-");
        try
        {
            string path = Path.Combine(directory, "file");
            CountingPool pool = new CountingPool();
            FilePipeWriter pipe = FilePipeWriter.Create(path, pool, durable: false);
            List<byte> expected = [];
            for (int round = 0; round < 3; round++)
            {
                for (int i = 0; i < 200; i++)
                {
                    byte[] copied = [(byte)i, (byte)round, 1];
                    byte[] lent = [(byte)i, (byte)round, 2, 3];
                    pipe.Write(copied);
                    pipe.Lend(lent);
                    expected.AddRange(copied);
                    expected.AddRange(lent);
                }

                Assert.Equal(200 * 7, pipe.UnflushedBytes);
                Assert.Equal(1, pool.Held);
                await pipe.FlushAsync(Ct);
                Assert.Equal(0, pool.Held);
            }

            await pipe.CompleteAsync();
            Assert.Equal(expected, await System.IO.File.ReadAllBytesAsync(path, Ct));
        }
        finally
        {
            Refusals.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task TheSegmentsGrowWithWhatTheyHold()
    {
        string directory = TestScratch.Create("vorticity-pipe-");
        try
        {
            string path = Path.Combine(directory, "file");
            CountingPool pool = new CountingPool();
            FilePipeWriter pipe = FilePipeWriter.Create(path, pool, durable: false);
            byte[] piece = new byte[1_000];
            new Random(3).NextBytes(piece);
            List<byte> expected = [];
            for (int i = 0; i < 1_000; i++)
            {
                pipe.Write(piece);
                expected.AddRange(piece);

                // Never more than twice what is written, the first segment aside.
                Assert.True(pool.Bytes <= Math.Max(16 * 1024, (2 * pipe.UnflushedBytes) + (256 * 1024)), $"{pool.Bytes} bytes held for {pipe.UnflushedBytes}");
            }

            Assert.Equal(16 * 1024, pool.First);
            await pipe.CompleteAsync();
            Assert.Equal(0, pool.Held);
            Assert.Equal(expected, await System.IO.File.ReadAllBytesAsync(path, Ct));
        }
        finally
        {
            Refusals.DeleteDirectory(directory);
        }
    }

    private sealed class CountingPool : MemoryPool<byte>
    {
        internal int Held { get; private set; }

        internal long Bytes { get; private set; }

        internal int First { get; private set; }

        public override int MaxBufferSize => int.MaxValue;

        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            First = First == 0 ? minBufferSize : First;
            Held++;
            Bytes += minBufferSize;
            return new Segment(this, minBufferSize);
        }

        protected override void Dispose(bool disposing)
        {
        }

        private sealed class Segment(CountingPool pool, int bytes) : IMemoryOwner<byte>
        {
            private bool _disposed;

            public Memory<byte> Memory { get; } = new byte[bytes];

            public void Dispose()
            {
                Assert.False(_disposed);
                _disposed = true;
                pool.Held--;
                pool.Bytes -= bytes;
            }
        }
    }
}
