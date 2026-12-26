using System;
using System.Buffers;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Vorticity.IO;
using Xunit;
using static Vorticity.Tests.IO.IoTestData;

namespace Vorticity.Tests.IO;

/// <summary>A Windows read that fails to start lets go of what it took: the destination it pinned is unpinned.</summary>
public sealed class OverlappedReadsTests
{
    [Fact]
    [SupportedOSPlatform("windows")]
    public unsafe void AReadThatFailsToStartUnpinsItsDestination()
    {
        Assert.SkipUnless(OverlappedReads.Available, "the reads of overlapped structures are 64-bit Windows'");
        using TempFile file = new TempFile(Pattern(4_096));

        // Opened as the library opens a file it reads through its completion port: File.OpenHandle binds an asynchronous handle
        // to the pool's port as it opens it, and a handle bound already cannot be bound again.
        using SafeFileHandle handle = NativeFile.OpenRead(file.Path_, out _);

        // A handle bound, then let go: the structure the read asks of it is refused, after the destination was pinned.
        ThreadPoolBoundHandle bound = OverlappedReads.Bind(handle, out bool skips);
        bound.Dispose();
        using OverlappedReads.Slot slot = new OverlappedReads.Slot();
        using CountedPins destination = new CountedPins(4_096);
        Assert.Throws<ObjectDisposedException>(() => slot.Start(handle, bound, skips, destination.Memory, 0));
        Assert.Equal(destination.Pins, destination.Unpins);
    }

    /// <summary>Bytes whose pins are counted, and the pins given back.</summary>
    private sealed unsafe class CountedPins(int length) : MemoryManager<byte>
    {
        private readonly byte[] _array = GC.AllocateArray<byte>(length, pinned: true);

        internal int Pins { get; private set; }

        internal int Unpins { get; private set; }

        public override Span<byte> GetSpan() => _array;

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            Pins++;
            return new MemoryHandle(System.Runtime.CompilerServices.Unsafe.AsPointer(ref _array[elementIndex]), default, this);
        }

        public override void Unpin() => Unpins++;

        protected override void Dispose(bool disposing)
        {
        }
    }
}
