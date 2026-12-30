using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The spill: a group by whose budget cannot hold its groups even once each writes packets of them to the scratch, and
/// delivers them one at a time, exact, everything held and every file given back.
/// </summary>
[Collection(nameof(MemoryPeaksCollection))]
[Trait("Category", "RunsAlone")]
public sealed partial class SpillTests
{
    private const int Keys = 200_000;

    [Theory]
    [InlineData(1, 20)]
    [InlineData(1, 10)]
    [InlineData(4, 20)]
    [InlineData(14, 20)]
    [InlineData(14, 10)]
    public async Task AGroupByItsBudgetCannotHoldSpillsAndEndsExact(int degree, int percent)
    {
        (string path, long[] expected) = await WriteAsync();
        string scratch = TestScratch.Create("vorticity-spill-");
        try
        {
            long peak = await PeakAsync(path, degree);
            QueryMemoryBudget budget = Budgets.Of(peak / 100 * percent);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation sums = Sums(file);
            int read = 0;
            await foreach (KeySum sum in sums.As<KeySum>().ToRecordsAsync(Ct))
            {
                Assert.Equal(expected[sum.Key], sum.Sum);
                read++;
            }

            Assert.Equal(Keys, read);
            GroupMetrics grouping = sums.Metrics.Grouping!;
            Assert.True(grouping.SpilledBytes > 0, $"no page written under {budget.CeilingBytes:N0} bytes of {peak:N0}");
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task AKeyOfAWideSpanSpillsTheValuesItMetAlone()
    {
        // Two million values, one in two met, over eight million rows, at fourteen lanes, each of which numbers the key by its
        // value: a budget that three such tables pass has them go to the scratch, the values no row met left out.
        const int span = 2_000_000;
        Row[] rows = new Row[8_000_000];
        for (int row = 0; row < rows.Length; row++)
        {
            rows[row] = new Row((int)(((ulong)row * 0x9E37_79B9_7F4A_7C15UL >> 24) % (span / 2)) * 2, row % 100);
        }

        // Both ends of the span met, so that the statistics bound the key to all of it.
        rows[0] = new Row(0, 0);
        rows[1] = new Row(span - 1, 0);
        Dictionary<int, long> expected = [];
        foreach (Row row in rows)
        {
            expected[row.Key] = expected.GetValueOrDefault(row.Key) + row.Value;
        }

        string path = Path.Combine(AppContext.BaseDirectory, "spill", $"paged-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path))
        {
            await writer.WriteAsync<Row>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        string scratch = TestScratch.Create("vorticity-spill-");
        try
        {
            // A value's page takes its record, its key and a number: 16 bytes.
            QueryMemoryBudget budget = Budgets.Of(3L * span * 16);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 14;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation sums = file.Scan<Row>().GroupBy(r => r.Key).Select(g => (g.Key, g.Sum(x => x.Value)));
            Dictionary<int, long> read = [];
            await foreach (KeySum sum in sums.As<KeySum>().ToRecordsAsync(Ct))
            {
                read.Add(sum.Key, sum.Sum);
            }

            Assert.Equal(expected, read);
            Assert.True(sums.Plan.LastSpilledBytes > 0, "no page written");
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task TwoQueriesSpillAtOnceAndBothEndExact()
    {
        (string path, long[] expected) = await WriteAsync();
        string scratch = TestScratch.Create("vorticity-spill-");
        try
        {
            long peak = await PeakAsync(path, 4);
            QueryMemoryBudget first = Budgets.Of(peak / 5);
            QueryMemoryBudget second = Budgets.Of(peak / 5);
            int[] read = await Task.WhenAll(ReadAsync(first), ReadAsync(second));
            Assert.Equal([Keys, Keys], read);
            Assert.Equal(0, first.ReservedBytes);
            Assert.Equal(0, second.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }

        async Task<int> ReadAsync(QueryMemoryBudget budget)
        {
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 4;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation sums = Sums(file);
            int count = 0;
            await foreach (KeySum sum in sums.As<KeySum>().ToRecordsAsync(Ct))
            {
                Assert.Equal(expected[sum.Key], sum.Sum);
                count++;
            }

            Assert.True(sums.Metrics.Grouping!.SpilledBytes > 0);
            return count;
        }
    }

    [Fact]
    public async Task ACancelledSpillLeavesNoFileAndNoReservation()
    {
        (string path, _) = await WriteAsync();
        string scratch = TestScratch.Create("vorticity-spill-");
        try
        {
            long peak = await PeakAsync(path, 4);
            QueryMemoryBudget budget = Budgets.Of(peak / 10);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 4;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            for (int after = 1; after <= 64; after *= 2)
            {
                using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                cancel.CancelAfter(TimeSpan.FromMilliseconds(after));

                // Done before the deadline, or called off by it: either ends with nothing reserved.
                await Refusals.ReadOrRefusedAsync<OperationCanceledException>(async () =>
                {
                    await foreach (KeySum _ in Sums(file).As<KeySum>().ToRecordsAsync(cancel.Token))
                    {
                    }
                });

                Assert.Equal(0, budget.ReservedBytes);
                Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            }
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(14)]
    public async Task AConsumerThatStopsAtItsFirstGroupGivesEverythingBack(int degree)
    {
        // The lanes still merge the other packets when the consumer leaves: they stop, and the query's memory and scratch are
        // given back once they are done, under a tenth of its peak as with all the room it takes.
        (string path, _) = await WriteAsync();
        string scratch = TestScratch.Create("vorticity-spill-");
        try
        {
            long peak = await PeakAsync(path, degree);
            foreach (long ceiling in (long[])[peak / 10, 1L << 30])
            {
                QueryMemoryBudget budget = Budgets.Of(ceiling);
                await using VortexSession session = VortexSession.Create(options =>
                {
                    options.MaxDegreeOfParallelism = degree;
                    options.MemoryBudget = budget;
                    options.ScratchDirectory = scratch;
                });

                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                Vorticity.Aggregation sums = Sums(file);
                await foreach (KeySum _ in sums.As<KeySum>().ToRecordsAsync(Ct))
                {
                    break;
                }

                Assert.Equal(0, budget.ReservedBytes);
                Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            }
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task AScratchThatCannotBeWrittenFailsTheQueryCleanly()
    {
        (string path, _) = await WriteAsync();
        try
        {
            long peak = await PeakAsync(path, 4);
            QueryMemoryBudget budget = Budgets.Of(peak / 10);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 4;
                options.MemoryBudget = budget;
                options.ScratchDirectory = Path.Combine(ScratchDirectories.Of(null), $"vorticity-absent-{Guid.NewGuid():N}", "scratch");
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            await Assert.ThrowsAnyAsync<IOException>(async () =>
            {
                await foreach (KeySum _ in Sums(file).As<KeySum>().ToRecordsAsync(Ct))
                {
                }
            });
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public async Task AScratchBudgetTheSpillPassesFailsTheQueryCleanly(int degree, bool ordered)
    {
        // A budget of 64 KiB of scratch, which the first part spilled passes, or the first run of the
        // sort of the groups an order spilled: the typed refusal, no file left, nothing reserved of
        // either budget.
        (string path, _) = await WriteAsync();
        string scratch = TestScratch.Create("vorticity-spill-");
        try
        {
            long peak = await PeakAsync(path, degree);
            QueryMemoryBudget budget = Budgets.Of(peak / 5);
            ScratchBudget room = new ScratchBudget(64 * 1024);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
                options.ScratchBudget = room;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            VortexMemoryException refused = await Assert.ThrowsAsync<VortexMemoryException>(async () =>
            {
                if (ordered)
                {
                    await file.Scan<Row>().With(new ScanOptions { BatchRows = 1_024 }).GroupBy(r => r.Key).OrderBy(g => g.Sum(x => x.Value)).Select(g => g.Key).ToListAsync(Ct);
                    return;
                }

                await foreach (KeySum _ in Sums(file).As<KeySum>().ToRecordsAsync(Ct))
                {
                }
            });
            Assert.Contains("scratch budget", refused.Message, StringComparison.Ordinal);
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Equal(0, room.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task AScratchBudgetTheSpillFitsChangesNothing()
    {
        (string path, long[] expected) = await WriteAsync();
        string scratch = TestScratch.Create("vorticity-spill-");
        try
        {
            long peak = await PeakAsync(path, 4);
            QueryMemoryBudget budget = Budgets.Of(peak / 10);
            ScratchBudget room = new ScratchBudget(1L << 30);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 4;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
                options.ScratchBudget = room;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation sums = Sums(file);
            int read = 0;
            await foreach (KeySum sum in sums.As<KeySum>().ToRecordsAsync(Ct))
            {
                Assert.Equal(expected[sum.Key], sum.Sum);
                read++;
            }

            Assert.Equal(Keys, read);
            Assert.True(sums.Metrics.Grouping!.SpilledBytes > 0);
            Assert.Equal(0, room.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AnOrderOverASpilledGroupBySortsItsGroupsInRuns(int degree)
    {
        // The groups held in memory, then each part spilled, through the filter before the order, into
        // the rows of a sort written in runs: the sums, then the key that
        // breaks their ties, as one sort of every group would order them; a window after the order cut
        // across the sorted rows.
        (string path, long[] expected) = await WriteAsync();
        string scratch = TestScratch.Create("vorticity-spill-");
        try
        {
            long peak = await PeakAsync(path, degree);
            QueryMemoryBudget budget = Budgets.Of(peak / 5);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            List<int> bySum = [.. Enumerable.Range(0, Keys).OrderBy(k => expected[k]).ThenBy(k => k)];
            Aggregation<int> ordered = file.Scan<Row>().With(new ScanOptions { BatchRows = 1_024 }).GroupBy(r => r.Key).OrderBy(g => g.Sum(x => x.Value)).Select(g => g.Key);
            Assert.Equal(bySum, await ordered.ToListAsync(Ct));
            Assert.True(ordered.Metrics.Grouping!.SpilledBytes > 0);

            List<int> filtered = [.. bySum.Where(k => expected[k] > 300).Reverse().Skip(1_000).Take(50_000)];
            Assert.Equal(
                [.. Enumerable.Range(0, Keys).Where(k => expected[k] > 300).OrderByDescending(k => expected[k]).ThenBy(k => k).Skip(1_000).Take(50_000)],
                await file.Scan<Row>().With(new ScanOptions { BatchRows = 1_024 }).GroupBy(r => r.Key)
                    .Where(g => g.Sum(x => x.Value) > 300L).OrderByDescending(g => g.Sum(x => x.Value)).Skip(1_000).Take(50_000).Select(g => g.Key).ToListAsync(Ct));
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    /// <summary>What the query reserves at most at <paramref name="degree"/>, its budget large.</summary>
    private static async Task<long> PeakAsync(string path, int degree)
    {
        QueryMemoryBudget large = Budgets.Of(1L << 30);
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MemoryBudget = large;
        });

        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        await foreach (KeySum _ in Sums(file).As<KeySum>().ToRecordsAsync(Ct))
        {
        }

        return large.PeakBytes;
    }

    private static Vorticity.Aggregation Sums(VortexFile file) =>
        file.Scan<Row>().With(new ScanOptions { BatchRows = 1_024 }).GroupBy(r => r.Key).Select(g => (g.Key, g.Sum(x => x.Value)));

    private static async Task<(string Path, long[] Expected)> WriteAsync()
    {
        const int rows = 1_200_000;
        Row[] data = new Row[rows];
        long[] expected = new long[Keys];
        for (int row = 0; row < rows; row++)
        {
            int key = row < Keys ? row : (int)(((ulong)row * 0x9E37_79B9_7F4A_7C15UL >> 24) % Keys);
            data[row] = new Row(key, row % 100);
            expected[key] += row % 100;
        }

        string path = Path.Combine(AppContext.BaseDirectory, "spill", $"spill-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path);
        await writer.WriteAsync<Row>(data, Ct);
        await writer.CompleteAsync(Ct);
        return (path, expected);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public partial record struct Row(int Key, long Value);

    [VortexRecord]
    public partial record struct KeySum(int Key, long Sum);
}
