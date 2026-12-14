using System;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>The order of a group by prefixes rents two blocks under the question's memory: refused the second, it keeps neither.</summary>
public sealed class PrefixOrderTests
{
    private const long Mib = 1L << 20;

    [Fact]
    public void AnOrderRefusedItsSecondBlockGivesTheFirstBack()
    {
        // 131 071 nodes and the root: the values take a block of 1 MiB, the depths one of 512 KiB, and the budget of
        // 1.25 MiB grants the first alone.
        PrefixTable table = new PrefixTable(measures: 1, memory: null);
        try
        {
            byte[] element = new byte[8];
            int[] nodes = new int[131_071];
            for (int i = 0; i < nodes.Length; i++)
            {
                BitConverter.TryWriteBytes(element, (long)i);
                nodes[i] = table.Child(0, element);
            }

            QueryMemoryBudget budget = new QueryMemoryBudget(5 * Mib / 4, QueryMemoryBudget.Process);
            using QueryMemory memory = new QueryMemory(budget);
            Assert.Throws<VortexMemoryException>(() => PrefixQuery.Order(
                table, nodes, memory, new PrefixAggregate(0, Ending: false), descending: true, lists: 1, TestContext.Current.CancellationToken));
            Assert.Equal(0, memory.Measured);
            Assert.Equal(0, memory.Held);
        }
        finally
        {
            table.Release();
        }
    }
}
