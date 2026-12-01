// What a lane's granule plans work in, kept by its scan context from one scan to the next.
//
// THE ORACLE IS THE ALLOCATOR: plans made over a kept scratch allocate the plans alone.
using System;
using Vorticity.Indexes;
using Xunit;

namespace Vorticity.Tests.Indexes;

public sealed class GranuleScratchTests
{
    /// <summary>
    /// A lane's plans are made for each scan of each object a question reads; over the scratch its context keeps, they
    /// allocate themselves alone, where plans of their own make an arena of nodes, a planner and their dictionaries, some
    /// twenty kilobytes each. The scratch hands its dictionaries over emptied.
    /// </summary>
    [Fact]
    public void PlansOverAKeptScratchAllocateThemselvesAlone()
    {
        GranuleScratch scratch = new GranuleScratch();
        _ = new GranulePlans(null!, null!, scratch: scratch);
        long before = GC.GetAllocatedBytesForCurrentThread();
        _ = new GranulePlans(null!, null!, scratch: scratch);
        long kept = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        _ = new GranulePlans(null!, null!);
        long own = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(kept * 20 < own, $"{kept} bytes over a kept scratch, {own} of their own");

        scratch.Sparse()[7] = true;
        Assert.Empty(scratch.Sparse());
    }

    /// <summary>
    /// A scan's plans take their ranges from the lane's store, one after the other, none over another's, until it is full;
    /// past it, arrays of their own. The next scan's plans take the store again from its start.
    /// </summary>
    [Fact]
    public void RangesComeFromTheLanesStoreUntilItIsFull()
    {
        GranuleScratch scratch = new GranuleScratch();
        _ = scratch.Plans();
        ArraySegment<(long Start, long End)> first = Segment(scratch.Ranges(1_000));
        ArraySegment<(long Start, long End)> second = Segment(scratch.Ranges(24));
        ArraySegment<(long Start, long End)> past = Segment(scratch.Ranges(1));
        Assert.Same(first.Array, second.Array);
        Assert.Equal((0, 1_000), (first.Offset, first.Count));
        Assert.Equal((1_000, 24), (second.Offset, second.Count));
        Assert.NotSame(first.Array, past.Array);
        Assert.Single(past.Array!);

        _ = scratch.Plans();
        ArraySegment<(long Start, long End)> again = Segment(scratch.Ranges(4));
        Assert.Same(first.Array, again.Array);
        Assert.Equal(0, again.Offset);

        static ArraySegment<(long Start, long End)> Segment(Memory<(long Start, long End)> ranges) =>
            System.Runtime.InteropServices.MemoryMarshal.TryGetArray<(long Start, long End)>(ranges, out ArraySegment<(long Start, long End)> segment)
                ? segment
                : throw new InvalidOperationException("ranges outside an array");
    }
}
