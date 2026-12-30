// The paths a rollup sums over its children: an emitter whose summed tree passes the most nodes keeps none, and is given up
// as it passes them, so that the merge holds no more than the bound and one child's tree of it.
//
// THE ORACLE IS THE REGIONS WRITTEN: each child's region built from a table of known paths, read back after the merge.
using System;
using System.Collections.Generic;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Vorticity.Indexes;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Indexes;

public sealed class PathMergeTests
{
    [Fact]
    public void AnEmitterThatPassesTheMostNodesIsGivenUpAsItPassesThem()
    {
        // Fifty children, each with 40 paths of its own below the emitter "wide" and the same 3 below "narrow".
        const int Most = 100;
        PathMerge merge = new PathMerge(Most);
        try
        {
            for (int child = 0; child < 50; child++)
            {
                merge.Add(PathCounts.From(Region(child)));
                Assert.True(merge.Nodes <= 3 + Most + 40 + 3, $"After child {child}, the merge holds {merge.Nodes} nodes.");
            }

            byte[]? written = merge.Finish();
            Assert.NotNull(written);
            PathCounts summed = PathCounts.From(written);
            int narrow = summed.Find("narrow"u8);
            int wide = summed.Find("wide"u8);
            Assert.True(summed.IsComplete(narrow));
            Assert.Equal(4, summed.TreeOf(narrow).Count);
            Assert.False(summed.IsComplete(wide));
        }
        finally
        {
            merge.Release();
        }
    }

    [Fact]
    public void AnEmitterUnderTheMostNodesKeepsItsSummedTree()
    {
        PathMerge merge = new PathMerge(1_000);
        try
        {
            for (int child = 0; child < 10; child++)
            {
                merge.Add(PathCounts.From(Region(child)));
            }

            PathCounts summed = PathCounts.From(merge.Finish()!);
            int wide = summed.Find("wide"u8);
            Assert.True(summed.IsComplete(wide));
            Assert.Equal(1 + (10 * 40), summed.TreeOf(wide).Count);
        }
        finally
        {
            merge.Release();
        }
    }

    /// <summary>A child's region: the emitter "wide" with 40 paths of one element named by the child, "narrow" with three shared ones.</summary>
    private static byte[] Region(int child)
    {
        PrefixTable table = new PrefixTable(measures: 1, MemoryAccount.Kept);
        try
        {
            Int128[] one = [1];
            int wide = table.Child(0, "wide"u8);
            for (int p = 0; p < 40; p++)
            {
                Leaf(table, wide, $"c{child}.p{p}", one);
            }

            int narrow = table.Child(0, "narrow"u8);
            foreach (string shared in (string[])["a", "b", "c"])
            {
                Leaf(table, narrow, shared, one);
            }

            return PathTrees.Write(table, [0], [1], [2], ListEnd.Last, new HashSet<int>());
        }
        finally
        {
            table.Release();
        }
    }

    private static void Leaf(PrefixTable table, int emitter, string name, Int128[] one)
    {
        int node = table.Child(emitter, System.Text.Encoding.UTF8.GetBytes(name));
        table.Add(node, 1, one, ending: false);
        table.Add(node, 1, one, ending: true);
        table.Add(emitter, 1, one, ending: false);
    }
}
