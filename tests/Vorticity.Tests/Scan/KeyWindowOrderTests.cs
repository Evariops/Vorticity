using System;
using System.Linq;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Scan;

/// <summary>
/// A key-ordered window's rows put in file order: the distinct rows ascending, and each of the window's rows' place among
/// them, whatever the window's order, its duplicates and the size of its rows.
/// </summary>
public sealed class KeyWindowOrderTests
{
    [Theory]
    [InlineData(1, 0L)]
    [InlineData(7, 0L)]
    [InlineData(4_096, 0L)]
    [InlineData(4_096, 1L << 54)]
    [InlineData(65_536, 0L)]
    [InlineData(65_536, long.MaxValue - 100_000L)]
    public void EveryRowFindsItsPlaceAmongTheDistinctRows(int count, long offset)
    {
        Random random = new Random(count);
        foreach (string shape in new[] { "ascending", "descending", "shuffled", "duplicated" })
        {
            long[] window = shape switch
            {
                "ascending" => [.. Enumerable.Range(0, count).Select(i => offset + (3L * i))],
                "descending" => [.. Enumerable.Range(0, count).Select(i => offset + (3L * (count - i)))],
                "shuffled" => [.. Enumerable.Range(0, count).Select(i => offset + (3L * i)).OrderBy(_ => random.Next())],
                _ => [.. Enumerable.Range(0, count).Select(_ => offset + random.Next(Math.Max(1, count / 4)))],
            };

            long[] sorted = new long[count];
            int[] at = new int[count];
            int distinct = KeyOrderedBatches.InFileOrder(window, sorted, at);

            long[] expected = [.. window.Distinct().Order()];
            Assert.Equal(expected.Length, distinct);
            Assert.Equal(expected, sorted[..distinct]);
            for (int i = 0; i < count; i++)
            {
                Assert.True(sorted[at[i]] == window[i], $"{shape}, {count} rows from {offset}: row {i}, {window[i]}, placed at {at[i]}");
            }
        }
    }
}
