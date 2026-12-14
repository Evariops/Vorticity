using System;
using System.Runtime.CompilerServices;
using Vorticity.Arrays;
using Xunit;

namespace Vorticity.Tests.Arrays;

/// <summary>
/// An arena a test makes is held until the test ends (<see cref="HeldArenas"/>): its buffers are pointers the collector does
/// not follow, so an arena a test dropped once it passed it to the library could be taken while the library read it, its
/// blocks given to another arena that wrote over them.
/// </summary>
public sealed class HeldArenasTests
{
    [Fact]
    public void AnArenaATestDropsIsHeldUntilTheTestEnds()
    {
        WeakReference dropped = Dropped();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.True(dropped.IsAlive, "an arena the test dropped was taken before the test ended");
    }

    /// <summary>An arena made and dropped, only a weak reference to it left.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Dropped()
    {
        CanonicalArena arena = new CanonicalArena();
        arena.Allocate(64, 8, out Span<byte> bytes);
        bytes.Fill(1);
        return new WeakReference(arena);
    }
}
