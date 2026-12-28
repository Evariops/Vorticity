using System;
using System.Linq;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The order of a group by prefixes: the first nodes of a window are those of the whole order, and the two blocks it rents
/// under the question's memory go back when the second is refused.
/// </summary>
public sealed class PrefixOrderTests
{
    private const long Mib = 1L << 20;

    /// <summary>
    /// 5 000 paths of up to four elements whose totals tie by the hundred: a window of any reach, taken from a heap or from
    /// the whole sort, holds the first nodes of the whole order, each in its place.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWindowHoldsTheFirstNodesOfTheWholeOrder(bool descending)
    {
        PrefixTable table = new PrefixTable(measures: 1, memory: null);
        try
        {
            Random random = new Random(41);
            byte[] element = new byte[8];
            int[] nodes = new int[5_000];
            for (int i = 0; i < nodes.Length; i++)
            {
                BitConverter.TryWriteBytes(element, (long)i);
                nodes[i] = table.Child(i < 100 ? 0 : nodes[random.Next(i / 10)], element);
                table.Add(nodes[i], rows: 1, [random.Next(50)], ending: true);
            }

            using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(16 * Mib, QueryMemoryBudget.Process));
            int[] whole = Ordered(nodes.Length);
            foreach (int keep in (int[])[0, 1, 2, 63, 100, 624, 625, 626, 4_999])
            {
                Assert.Equal(whole[..keep], Ordered(keep)[..keep]);
            }

            Assert.Equal(0, memory.Held);

            int[] Ordered(int keep)
            {
                int[] ordered = [.. nodes];
                PrefixQuery.Order(table, ordered, memory, new PrefixAggregate(0, Ending: false), descending, lists: 1, keep, TestContext.Current.CancellationToken);
                return ordered;
            }
        }
        finally
        {
            table.Release();
        }
    }

    [Fact]
    public void AnOrderItsBudgetDoesNotHoldIsMadeAndGivesEverythingBack()
    {
        // 131 071 nodes and the root: the values take a block of 1 MiB, the depths one of 512 KiB, and the budget of
        // 1.25 MiB holds the first alone.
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
            int[] ordered = [.. nodes];
            PrefixQuery.Order(
                table, ordered, memory, new PrefixAggregate(0, Ending: false), descending: true, lists: 1, keep: long.MaxValue, TestContext.Current.CancellationToken);
            Assert.Equal(nodes, Enumerable.Order(ordered));
            Assert.True(budget.PeakBytes > 5 * Mib / 4, $"{budget.PeakBytes:N0} bytes held at most");
            Assert.Equal(0, memory.Measured);
            Assert.Equal(0, memory.Held);
        }
        finally
        {
            table.Release();
        }
    }
}
