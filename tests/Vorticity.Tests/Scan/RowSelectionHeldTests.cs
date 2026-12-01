// A take whose owner holds its positions unchanged until the scan ends, as the engine's own takes do:
// a list that ascends, each row in the file, is read where it lies, and any other is sorted into a
// copy of its own as a caller's list is. Both select the same rows.
using System;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Scan;

public sealed class RowSelectionHeldTests
{
    private const long FileRows = 1_000;

    [Fact]
    public void AListThatAscendsIsReadWhereItLies()
    {
        // A rented array is longer than the rows it holds: the selection takes the rows, not the array.
        // Ten thousand rows, which a copy would take 80 KB for.
        long[] rented = new long[16_384];
        for (int i = 0; i < 10_000; i++)
        {
            rented[i] = 7 + (3L * i);
        }

        RowSelection.Held(rented.AsMemory(0, 10), 1_000_000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        RowSelection held = RowSelection.Held(rented.AsMemory(0, 10_000), 1_000_000);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 1_024, $"the selection allocated {allocated} bytes, a copy of the rows");
        Assert.Equal(10_000, held.Count);
        Assert.Equal(new RowRange(7, 7 + (3L * 9_999) + 1), held.Bounds);

        long[] rows = [3, 17, 18, 400, 999];
        Same(RowSelection.Create(rows, FileRows), RowSelection.Held(rows, FileRows));
    }

    [Theory]
    [InlineData(new long[] { 400, 3, 17, 3, 999 })]
    [InlineData(new long[] { 3, 3, 17 })]
    [InlineData(new long[] { 17, 3 })]
    public void AnyOtherListIsSortedAsACallersIs(long[] rows) =>
        Same(RowSelection.Create(rows, FileRows), RowSelection.Held(rows, FileRows));

    [Fact]
    public void AListThatStartsInsideAnArrayIsCopied()
    {
        long[] array = [1, 3, 17, 400];
        Same(RowSelection.Create(array.AsSpan(1), FileRows), RowSelection.Held(array.AsMemory(1), FileRows));
    }

    [Theory]
    [InlineData(new long[] { 3, 1_000 })]
    [InlineData(new long[] { -1, 3 })]
    public void ARowOutsideTheFileIsRefused(long[] rows) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => RowSelection.Held(rows, FileRows));

    [Fact]
    public void NoRowSelectsNothing() => Assert.Equal(0, RowSelection.Held(ReadOnlyMemory<long>.Empty, FileRows).Count);

    private static void Same(RowSelection expected, RowSelection actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(expected.Bounds, actual.Bounds);
        int[] want = new int[expected.Count];
        int[] got = new int[actual.Count];
        foreach (RowRange split in (ReadOnlySpan<RowRange>)[new RowRange(0, 10), new RowRange(10, 400), new RowRange(400, FileRows)])
        {
            Assert.Equal(want.AsSpan(0, expected.LocalIndices(split, want)).ToArray(), got.AsSpan(0, actual.LocalIndices(split, got)).ToArray());
        }
    }

    /// <summary>The rows of a list in file order that a selection holds, counted by merging the two, as one row at a time counts them.</summary>
    [Fact]
    public void CountsTheRowsOfAnAscendingListItHolds()
    {
        Random random = new(347);
        foreach (int taken in (int[])[0, 1, 50, 5_000])
        {
            foreach (int asked in (int[])[0, 1, 300, 20_000])
            {
                long[] take = new long[taken];
                for (int i = 0; i < taken; i++)
                {
                    take[i] = random.NextInt64(100_000);
                }

                RowSelection selection = RowSelection.Create(take, 100_000);
                System.Collections.Generic.SortedSet<long> rows = [];
                while (rows.Count < asked)
                {
                    rows.Add(random.Next(4) == 0 && taken > 0 ? take[random.Next(taken)] : random.NextInt64(100_000));
                }

                long[] list = [.. rows];
                System.Collections.Generic.HashSet<long> held = [.. take];
                long expected = 0;
                foreach (long row in list)
                {
                    expected += held.Contains(row) ? 1 : 0;
                }

                Assert.Equal(expected, selection.CountAmong(list));
            }
        }
    }

    /// <summary>A selection's rows inside a split, as the split's own indices, as one row at a time rebases them.</summary>
    [Fact]
    public void RebasesTheRowsInsideASplit()
    {
        Random random = new(353);
        long[] take = new long[30_000];
        for (int i = 0; i < take.Length; i++)
        {
            take[i] = random.NextInt64(1_000_000);
        }

        RowSelection selection = RowSelection.Create(take, 1_000_000);
        System.Collections.Generic.SortedSet<long> held = [.. take];
        foreach ((long start, long end) in ((long, long)[])[(0, 1_000_000), (1, 2), (17, 70_000), (499_999, 600_001), (999_990, 1_000_000)])
        {
            int[] expected = [.. System.Linq.Enumerable.Select(held.GetViewBetween(start, end - 1), row => (int)(row - start))];
            int[] actual = new int[30_000];
            int count = selection.LocalIndices(new RowRange(start, end), actual);
            Assert.Equal(expected, actual[..count]);
        }
    }
}
