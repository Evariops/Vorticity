using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Paging;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// Entries of one size put in order under a query's memory: whole and exact whatever the budget, those of several lanes in
/// one order, in memory while they fit and in runs of the scratch past that, merged by levels when they are many.
/// </summary>
public sealed class OrderedSpillTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The entries in the order of integers.</summary>
    private readonly struct Ascending : IComparer<long>
    {
        public int Compare(long x, long y) => x.CompareTo(y);
    }

    [Theory]
    [InlineData(1, 0, 1 << 30, false)]
    [InlineData(1, 100_000, 1 << 30, false)]
    [InlineData(4, 100_000, 1 << 30, false)]
    [InlineData(1, 100_000, 128 << 10, true)]
    [InlineData(4, 100_000, 1 << 20, true)]
    [InlineData(3, 700_000, 128 << 10, true)]
    public async Task EveryEntryComesBackOnceInOrder(int lanes, int count, long bytes, bool spills)
    {
        string scratch = TestScratch.Create("vorticity-ordered-");
        QueryMemoryBudget budget = Budgets.Of(bytes);
        try
        {
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });
            Random random = new Random(count + lanes);
            long[] expected = new long[count];
            using (Work work = QueryMemoryBudget.Start(session))
            {
                OrderedSpill<long, Ascending>[] each = [.. Enumerable.Range(0, lanes).Select(_ => new OrderedSpill<long, Ascending>(work))];
                int added = 0;
                for (int batch = 0; added < count; batch++)
                {
                    int rows = Math.Min(count - added, 1 + random.Next(2_000));
                    for (int i = added; i < added + rows; i++)
                    {
                        expected[i] = random.Next(50_000);
                    }

                    await AddAsync(each[batch % lanes], expected.AsMemory(added, rows));
                    added += rows;
                }

                Assert.Equal(spills, work.File.WrittenBytes > 0);
                List<long> read = [];
                using (OrderedEntries<long, Ascending> entries = await OrderedEntries<long, Ascending>.OpenAsync(each, work, Ct))
                {
                    while (await entries.NextAsync(Ct))
                    {
                        Assert.False(entries.Page.IsEmpty);
                        read.AddRange(entries.Page);
                    }

                    Assert.False(await entries.NextAsync(Ct));
                }

                Array.Sort(expected);
                Assert.Equal(expected, read);
                foreach (OrderedSpill<long, Ascending> spill in each)
                {
                    spill.Dispose();
                }

                Assert.Equal(0, work.Taken);
            }

            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            Assert.True(budget.PeakBytes <= bytes, $"{budget.PeakBytes:N0} bytes held at most under {bytes:N0}");
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    /// <summary>Adds <paramref name="entries"/> within a step, made again once it has the room it was refused.</summary>
    private static async Task AddAsync(OrderedSpill<long, Ascending> spill, ReadOnlyMemory<long> entries)
    {
        while (true)
        {
            using Step step = await spill.Space!.StepAsync(Ct);
            try
            {
                entries.Span.CopyTo(spill.Add(entries.Length));
                return;
            }
            catch (VortexMemoryException) when (spill.Space.IsRefused)
            {
            }
        }
    }
}
