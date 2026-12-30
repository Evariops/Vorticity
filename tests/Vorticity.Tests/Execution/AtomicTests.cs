using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;
using Xunit;

namespace Vorticity.Tests.Execution;

/// <summary>
/// A value of 64 bits that threads share is read and changed whole wherever it lies: within a line of the cache or, as an object's
/// may in a 32-bit process, across two, where a locked instruction would hold the bus of every core.
/// </summary>
public sealed unsafe class AtomicTests
{
    private const int Threads = 4;
    private const int Rounds = 50_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Where a value lies past a line's start: at it, at a multiple of four within it, and across its end.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(60)]
    public async Task EveryThreadsChangesAreKept(int offset)
    {
        using Cells cells = new Cells(offset);
        await Task.WhenAll(Enumerable.Range(0, Threads).Select(thread => Task.Run(
            () =>
            {
                for (int i = 0; i < Rounds; i++)
                {
                    Atomic.Add(ref cells.First, 3);
                    Atomic.Decrement(ref cells.First);
                    long seen = Atomic.Read(ref cells.Second);
                    while (Atomic.CompareExchange(ref cells.Second, seen + 1, seen) is var found && found != seen)
                    {
                        seen = found;
                    }
                }
            },
            Ct)));
        Assert.Equal(2L * Threads * Rounds, Atomic.Read(ref cells.First));
        Assert.Equal((long)Threads * Rounds, Atomic.Exchange(ref cells.Second, -1));
        Assert.Equal(-1, Atomic.Read(ref cells.Second));
    }

    /// <summary>What the changes of a value across two lines come to in a 32-bit process, on any: a reader never finds half of one.</summary>
    [Fact]
    public async Task AValueAcrossTwoLinesIsNeverReadInHalves()
    {
        using Cells cells = new Cells(60);
        nint at = cells.Address;
        Assert.True(Atomic.Straddles((long*)at));
        using CancellationTokenSource done = new CancellationTokenSource();
        Task writing = Task.Run(
            () =>
            {
                for (int i = 0; i < 4 * Rounds; i++)
                {
                    _ = Atomic.ExchangeApart((long*)at, i % 2 == 0 ? -1 : 0);
                }

                done.Cancel();
            },
            Ct);
        await Task.WhenAll(Enumerable.Range(1, Threads).Select(_ => Task.Run(
            () =>
            {
                while (!done.IsCancellationRequested)
                {
                    Assert.InRange(Atomic.ReadApart((long*)at), -1, 0);
                }
            },
            Ct)));
        await writing;
        Assert.Equal(5, Atomic.AddApart((long*)at, 5));
        Assert.Equal(5, Atomic.CompareExchangeApart((long*)at, 7, expected: 4));
        Assert.Equal(5, Atomic.CompareExchangeApart((long*)at, 7, expected: 5));
        Assert.Equal(7, Atomic.ReadApart((long*)at));
    }

    [Fact]
    public void AnUnsignedAndADoubleAreTheirBits()
    {
        ulong count = ulong.MaxValue;
        Assert.Equal(1UL, Atomic.Add(ref count, 2));
        Assert.Equal(1UL, Atomic.CompareExchange(ref count, 9, 1));
        Assert.Equal(9UL, Atomic.Read(ref count));
        double value = 0.5;
        Assert.Equal(0.5, Atomic.CompareExchange(ref value, -0.0, 0.5));
        Assert.Equal(-0.0, Atomic.Exchange(ref value, double.NaN));
        Assert.True(double.IsNaN(Atomic.Read(ref value)));
        Atomic.Write(ref value, 2.5);
        Assert.Equal(2.5, Atomic.Read(ref value));
    }

    /// <summary>Two values, two lines apart, each so many bytes past the start of a line.</summary>
    private sealed class Cells : IDisposable
    {
        private readonly GCHandle _pin;

        internal Cells(int offset)
        {
            _pin = GCHandle.Alloc(new byte[512], GCHandleType.Pinned);
            Address = ((_pin.AddrOfPinnedObject() + 63) & ~63) + offset;
        }

        internal nint Address { get; }

        internal ref long First => ref *(long*)Address;

        internal ref long Second => ref *(long*)(Address + 128);

        public void Dispose() => _pin.Free();
    }
}
