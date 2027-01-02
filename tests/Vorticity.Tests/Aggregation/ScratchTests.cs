using System;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>A scratch block whose growth fails holds nothing after: its owner's next give back gives nothing twice.</summary>
public sealed class ScratchTests
{
    [Fact]
    public void AGrowthThatFailsLeavesTheScratchEmpty()
    {
        ScratchBlock<long> block = ScratchBlock<long>.Rent(16);
        Assert.False(block.IsDefault);

        // 2^29 longs take 2^32 bytes, past what an array's length counts: the rent fails before allocating anything.
        Assert.Throws<OverflowException>(() => Scratch.Grow(ref block, 1 << 29));
        Assert.True(block.IsDefault, "The scratch still names the bytes it gave back.");
        Scratch.Return(ref block);
    }
}
