using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The sort of a result: under a budget a tenth of its rows, written to
/// the scratch in sorted runs and merged back, exact, ties in the result's order, a null last and
/// NaN after +∞, its peak within the budget, every run's file gone once it is read.
/// </summary>
public sealed partial class ExternalSortTests
{
    private const int Rows = 400_000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AResultTenTimesItsBudgetSortsInRunsAndEndsExact(bool descending)
    {
        Row[] rows = Rows_();
        string path = await WriteAsync(rows);
        string scratch = TestScratch.Create("vorticity-sort-");
        try
        {
            // What the result holds sorted in memory, under a large budget: the sort reserves it.
            long whole = await PeakAsync(path, descending, new QueryMemoryBudget(1L << 30), scratch);
            QueryMemoryBudget budget = new QueryMemoryBudget(whole / 10);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 1;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            List<NameValue> sorted = [];
            bool spilled = false;
            await foreach (NameValue row in Sorted(file, descending).ToRecordsAsync(Ct))
            {
                spilled |= sorted.Count == 0 && Directory.EnumerateFileSystemEntries(scratch).Any();
                sorted.Add(row);
            }

            Assert.True(spilled, "no run written");
            Assert.Equal(Expected(rows, descending), sorted);
            Assert.True(budget.PeakBytes <= budget.CeilingBytes, $"{budget.PeakBytes:N0} bytes at most under {budget.CeilingBytes:N0}");
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// Under a budget two hundred times smaller than the result, the runs number in the hundreds and their cursors' blocks
    /// pass the budget together: they are merged in passes, as many at a time as the budget holds blocks of, the runs of a
    /// pass deleted once merged, and the result ends exact within the budget, every file gone.
    /// </summary>
    [Fact]
    public async Task AResultTwoHundredTimesItsBudgetMergesItsRunsInPasses()
    {
        Row[] rows = Rows_();
        string path = await WriteAsync(rows);
        string scratch = TestScratch.Create("vorticity-sort-");
        try
        {
            long whole = await PeakAsync(path, descending: false, new QueryMemoryBudget(1L << 30), scratch);
            QueryMemoryBudget budget = new QueryMemoryBudget(whole / 200);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 1;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            List<NameValue> sorted = [];
            int runs = 0;
            await foreach (NameValue row in Sorted(file, descending: false).ToRecordsAsync(Ct))
            {
                if (sorted.Count == 0)
                {
                    // A run's files are named by the run and their number.
                    runs = Directory.EnumerateFileSystemEntries(scratch, "*", SearchOption.AllDirectories)
                        .Select(static file => Path.GetFileName(file).Split('.')[0]).Distinct().Count();
                }

                sorted.Add(row);
            }

            // The sort writes seventeen runs here, and the budget holds the blocks of two: one merge read all seventeen, each
            // its block and its open file; the levels leave the last merge two to read, a file of each open at a time.
            Assert.InRange(runs, 1, 4);
            Assert.Equal(Expected(rows, descending: false), sorted);
            Assert.True(budget.PeakBytes <= budget.CeilingBytes, $"{budget.PeakBytes:N0} bytes at most under {budget.CeilingBytes:N0}");
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// Refused memory at random wherever it takes some, as it gathers its rows, writes them in runs, and delivers them from its
    /// store or merged from the runs, a sort waits for what it lacked and builds that much again: it ends with every row in
    /// its place, nothing held, nothing counted that it does not hold, and no run left.
    /// </summary>
    [Theory]
    [InlineData(3_000, 1 << 30, 2)]
    [InlineData(3_000, 1 << 30, 5)]
    [InlineData(60_000, 3 << 20, 5)]
    [InlineData(60_000, 3 << 20, 40)]
    public async Task ASortRefusedMemoryWhereverItTakesSomeEndsExact(int count, int budgetBytes, int oneIn)
    {
        Row[] rows = Rows_()[..count];
        long[] expected = [.. rows.OrderBy(r => r.Value is null).ThenBy(r => r.Value is { } v && double.IsNaN(v)).ThenBy(r => r.Value ?? 0).Select(r => r.Id)];
        string path = await WriteAsync(rows);
        string scratch = TestScratch.Create("vorticity-sort-");
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(budgetBytes);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 2;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            long refusals = 0;
            for (int seed = 0; seed < 4; seed++)
            {
                List<long> sorted = [];
                using (QueryMemory memory = QueryMemory.Start(session))
                {
                    SortKey key = new SortKey(new ColumnFieldExpr("Value"), file.Schema[2].Type, Descending: false);
                    await using ExternalSort sort = new ExternalSort(session, file.Schema, [key], [0], memory, batchRows: 4_096);
                    int batches = 0;
                    await foreach (RecordBatch batch in file.ScanSource.Rows.BatchesAsync(new ScanSpec { Options = ScanOptions.Default with { BatchRows = 2_048 } }, new ScanCounters()).WithCancellation(Ct))
                    {
                        // Not refused under the large budget, for the rows to stay in memory: refused, they are written.
                        using InjectedRefusals adding = InjectedRefusals.Arm(budgetBytes < 1 << 30 ? oneIn : int.MaxValue, seed + (100 * batches++));
                        await sort.AddAsync(batch, Ct);
                        refusals += adding.Refused;
                        Assert.True(memory.Measured >= 0, $"{memory.Measured:N0} bytes measured");
                    }

                    using InjectedRefusals delivering = InjectedRefusals.Arm(oneIn, seed);
                    await using IAsyncEnumerator<RecordBatch> ordered = await sort.SortedAsync(Ct);
                    Assert.Equal(budgetBytes < 1 << 30, Directory.EnumerateFileSystemEntries(scratch).Any());
                    while (await ordered.MoveNextAsync())
                    {
                        sorted.AddRange(ordered.Current.Column(0).AsPrimitive<long>().Values);
                        Assert.True(memory.Measured >= 0, $"{memory.Measured:N0} bytes measured");
                    }

                    refusals += delivering.Refused;
                }

                Assert.Equal(expected, sorted);
                Assert.Equal(0, budget.ReservedBytes);
                Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            }

            Assert.True(refusals > 0, "no take was refused: the refusals did not reach the sort");
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// A sort whose query waits for memory holds none: its rows are written as a run, and the blocks they lay in go back,
    /// those a run written before left it too, however few rows came since.
    /// </summary>
    [Theory]
    [InlineData(1 << 30, false)]
    [InlineData(4 << 20, true)]
    public async Task ASortWhoseQueryWaitsForMemoryHoldsNoBlock(int budgetBytes, bool wrote)
    {
        Row[] rows = Rows_()[..60_000];
        string path = await WriteAsync(rows);
        string scratch = TestScratch.Create("vorticity-sort-");
        try
        {
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MemoryBudget = new QueryMemoryBudget(budgetBytes);
                options.ScratchDirectory = scratch;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            using QueryMemory memory = QueryMemory.Start(session);
            SortKey key = new SortKey(new ColumnFieldExpr("Id"), file.Schema[0].Type, Descending: true);
            await using ExternalSort sort = new ExternalSort(session, file.Schema, [key], [0], memory, batchRows: 4_096);
            await foreach (RecordBatch batch in file.ScanSource.Rows.BatchesAsync(new ScanSpec(), new ScanCounters()).WithCancellation(Ct))
            {
                await sort.AddAsync(batch, Ct);
            }

            Assert.Equal(wrote, Directory.EnumerateFileSystemEntries(scratch).Any());
            Assert.True(memory.BlocksHeld > 0);
            await sort.GiveWayAsync(Ct);
            Assert.Equal(0, memory.BlocksHeld);
            Assert.Equal(0, memory.Held);
            Assert.Equal(0, memory.Measured);

            List<long> sorted = [];
            await using IAsyncEnumerator<RecordBatch> ordered = await sort.SortedAsync(Ct);
            while (await ordered.MoveNextAsync())
            {
                sorted.AddRange(ordered.Current.Column(0).AsPrimitive<long>().Values);
            }

            Assert.Equal([.. rows.Select(r => r.Id).OrderDescending()], sorted);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task AConsumerThatStopsLeavesNoRunBehind()
    {
        Row[] rows = Rows_();
        string path = await WriteAsync(rows);
        string scratch = TestScratch.Create("vorticity-sort-");
        try
        {
            long whole = await PeakAsync(path, descending: false, new QueryMemoryBudget(1L << 30), scratch);
            QueryMemoryBudget budget = new QueryMemoryBudget(whole / 10);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 1;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            await foreach (NameValue _ in Sorted(file, descending: false).ToRecordsAsync(Ct))
            {
                break;
            }

            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// A run the system will not delete as the sort ends stays reserved in the scratch budget, since its bytes are still on
    /// the disk, and is counted; the next sort that writes runs there deletes it once a day old.
    /// </summary>
    [Fact]
    public async Task ARunTheSystemKeepsStaysReservedAndTheNextSortSweepsItADayOld()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows keeps a file by its open handles, which the sort closes before it deletes.");
            return;
        }

        Row[] rows = Rows_();
        string path = await WriteAsync(rows);
        string scratch = TestScratch.Create("vorticity-sort-");
        using Diagnostics.SwallowedFailuresTests.Counted kept = new Diagnostics.SwallowedFailuresTests.Counted("vortex.files.left_behind", "sort.run");
        try
        {
            long whole = await PeakAsync(path, descending: false, new QueryMemoryBudget(1L << 30), scratch);
            ScratchBudget disk = new ScratchBudget(1L << 40);
            await using (VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 1;
                options.MemoryBudget = new QueryMemoryBudget(whole / 10);
                options.ScratchDirectory = scratch;
                options.ScratchBudget = disk;
            }))
            {
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                await foreach (NameValue _ in Sorted(file, descending: false).ToRecordsAsync(Ct))
                {
                    // The runs are written: the scratch turns read-only, and the sort's end may delete none.
                    System.IO.File.SetUnixFileMode(scratch, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    break;
                }
            }

            System.IO.File.SetUnixFileMode(scratch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string[] left = Directory.GetFiles(scratch);
            Assert.NotEmpty(left);
            Assert.True(kept.Count >= left.Length, $"{kept.Count} runs counted kept of the {left.Length} left");
            Assert.True(disk.ReservedBytes > 0, "the runs left stay reserved");

            foreach (string run in left)
            {
                System.IO.File.SetLastWriteTimeUtc(run, DateTime.UtcNow.AddDays(-2));
            }

            await PeakAsync(path, descending: false, new QueryMemoryBudget(whole / 10), scratch);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            System.IO.File.SetUnixFileMode(scratch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// Under a budget whose stores hold a hundred thousand rows, each is cut in a run a lane, sorted and written side by side:
    /// more runs than stores, their ties still in the order the rows came in, within the budget.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoreOfManyRowsIsWrittenInARunALane(bool descending)
    {
        Row[] rows = Rows_();
        string path = await WriteAsync(rows);
        string scratch = TestScratch.Create("vorticity-sort-");
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(48L << 20);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 4;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            List<NameValue> sorted = [];
            int runs = 0;
            await foreach (NameValue row in Sorted(file, descending).ToRecordsAsync(Ct))
            {
                if (sorted.Count == 0)
                {
                    runs = Directory.EnumerateFileSystemEntries(scratch).Count();
                }

                sorted.Add(row);
            }

            Assert.Equal(Expected(rows, descending), sorted);

            // A run of 32 768 rows at the fewest: more of them than stores of a hundred thousand.
            Assert.InRange(runs, 8, Rows / 32_768);
            Assert.True(budget.PeakBytes <= budget.CeilingBytes, $"{budget.PeakBytes:N0} bytes at most under {budget.CeilingBytes:N0}");
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// The runs merged by a key of every kind, in both directions, alone and before another: numbers with nulls, decimals of 64
    /// bits and past them, texts that part within their first eight bytes, after them or by their length alone,
    /// truths and keys the rows nearly come in the order of. Many rows share a key: ties keep the order they came in.
    /// </summary>
    [Theory]
    [InlineData(24, 1)]
    [InlineData(4, 1)]
    [InlineData(24, 4)]
    public async Task RunsMergeInTheOrderOfAKeyOfAnyKind(int budgetOfMegabytesInEighths, int degree)
    {
        Wide[] rows = WideRows();
        string directory = Path.Combine(AppContext.BaseDirectory, "external-sort");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"wide-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        string scratch = TestScratch.Create("vorticity-sort-");
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Wide>(path))
        {
            await writer.WriteAsync<Wide>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget((long)budgetOfMegabytesInEighths << 17);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);

            Comparer<string?> texts = NullLast<string>(string.CompareOrdinal);
            Comparer<string?> textsDown = NullLast<string>((a, b) => string.CompareOrdinal(b, a));
            Comparer<int?> numbers = NullLastValue<int>((a, b) => a.CompareTo(b));
            Comparer<int?> numbersDown = NullLastValue<int>((a, b) => b.CompareTo(a));
            await SameAsync(rows.OrderBy(r => r.Number, numbers), scan => scan.OrderBy(r => r.Number));
            await SameAsync(rows.OrderBy(r => r.Number, numbersDown), scan => scan.OrderByDescending(r => r.Number));
            await SameAsync(rows.OrderBy(r => r.Text, texts), scan => scan.OrderBy(r => r.Text));
            await SameAsync(rows.OrderBy(r => r.Text, textsDown), scan => scan.OrderByDescending(r => r.Text));
            await SameAsync(rows.OrderBy(r => r.Price), scan => scan.OrderBy(r => r.Price));
            await SameAsync(rows.OrderByDescending(r => r.Price), scan => scan.OrderByDescending(r => r.Price));
            await SameAsync(rows.OrderBy(r => r.Large), scan => scan.OrderBy(r => r.Large));
            await SameAsync(rows.OrderByDescending(r => r.Large), scan => scan.OrderByDescending(r => r.Large));
            await SameAsync(rows.OrderBy(r => r.Truth), scan => scan.OrderBy(r => r.Truth));
            await SameAsync(rows.OrderByDescending(r => r.Unsigned), scan => scan.OrderByDescending(r => r.Unsigned));
            await SameAsync(rows.OrderBy(r => r.Id), scan => scan.OrderBy(r => r.Id));
            await SameAsync(rows.OrderByDescending(r => r.Id), scan => scan.OrderByDescending(r => r.Id));
            // A chain of keys, the order of a group by of one row a group.
            List<Chained> chained = [];
            await foreach (Chained row in file.Scan<Wide>()
                .GroupBy(r => r.Id)
                .OrderBy(g => g.Max(r => r.Number)).ThenByDescending(g => g.Max(r => r.Large)).ThenBy(g => g.Key)
                .Select(g => (g.Key, g.Max(r => r.Number), g.Max(r => r.Large))).As<Chained>()
                .ToRecordsAsync(Ct))
            {
                chained.Add(row);
            }

            Assert.Equal(rows.OrderBy(r => r.Number, numbers).ThenByDescending(r => r.Large).ThenBy(r => r.Id).Select(r => new Chained(r.Id, r.Number, r.Large)), chained);
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));

            async Task SameAsync(IEnumerable<Wide> expected, Func<Scan<Wide>, Scan<Wide>> sort)
            {
                List<Wide> sorted = [];
                bool spilled = false;
                Scan<Wide> scan = file.Scan<Wide>().Select(r => (r.Id, r.Number, r.Text, r.Price, r.Large, r.Truth, r.Unsigned)).As<Wide>();
                await foreach (Wide row in sort(scan).ToRecordsAsync(Ct))
                {
                    spilled |= sorted.Count == 0 && Directory.EnumerateFileSystemEntries(scratch).Any();
                    sorted.Add(row);
                }

                Assert.True(spilled, "no run written");
                Assert.Equal(expected, sorted);
                Assert.True(degree > 1 || budget.PeakBytes <= budget.CeilingBytes, $"{budget.PeakBytes:N0} bytes at most under {budget.CeilingBytes:N0}");
                Assert.Equal(0, budget.ReservedBytes);
                Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            }
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }

        static Comparer<T?> NullLast<T>(Comparison<T> values)
            where T : class =>
            Comparer<T?>.Create((a, b) => a is null || b is null ? (a is null).CompareTo(b is null) : values(a, b));

        static Comparer<T?> NullLastValue<T>(Comparison<T> values)
            where T : struct =>
            Comparer<T?>.Create((a, b) => a is null || b is null ? (a is null).CompareTo(b is null) : values(a.Value, b.Value));
    }

    private static Wide[] WideRows()
    {
        Wide[] rows = new Wide[50_000];
        for (int row = 0; row < rows.Length; row++)
        {
            ulong mix = (ulong)row * 0x9E37_79B9_7F4A_7C15UL;
            int some = (int)((mix >> 24) % 9_000);

            // Nulls in one stretch of the rows alone: a run may hold blocks with none beside blocks with some.
            int? number = row > 20_000 && row % 3 == 0 ? null : some % 7 == 0 ? int.MaxValue : some - 4_500;
            string? text = (some % 11) switch
            {
                0 => row % 2 == 0 ? null : string.Empty,
                1 => new string('k', some % 12),
                2 => "a name " + (some % 100),
                3 => "a name longer than a word " + (some % 700),
                4 => "é" + (some % 50),
                5 => "k\0",
                _ => some.ToString("D5", System.Globalization.CultureInfo.InvariantCulture),
            };
            decimal large = (some % 5) switch
            {
                0 => 79_228_162_514_264_337_593_543.95m - some,
                1 => -79_228_162_514_264_337_593_543.95m + some,
                2 => 92_233_720_368_547_758.07m + ((some % 3) * 0.01m),
                3 => -92_233_720_368_547_758.08m - ((some % 3) * 0.01m),
                _ => (some - 4_500) / 100m,
            };
            rows[row] = new Wide(row ^ 1, number, text, (some - 4_500) / 100m, large, some % 2 == 0, some % 4 == 0 ? ulong.MaxValue - (ulong)some : (ulong)some);
        }

        return rows;
    }

    /// <summary>The rows sorted by their value, ties in the order they came, a null last and NaN after +∞ whichever the direction of the others.</summary>
    private static List<NameValue> Expected(Row[] rows, bool descending)
    {
        IEnumerable<NameValue> values = rows.Select(r => new NameValue(r.Name, r.Value));
        Comparer<double?> floats = Comparer<double?>.Create((a, b) =>
            a is null || b is null ? (a is null).CompareTo(b is null)
            : double.IsNaN(a.Value) || double.IsNaN(b.Value) ? (descending ? -1 : 1) * double.IsNaN(a.Value).CompareTo(double.IsNaN(b.Value))
            : (descending ? -1 : 1) * (a.Value == b.Value ? 0 : a.Value.CompareTo(b.Value)));
        return [.. values.OrderBy(v => v.Value, floats)];
    }

    private static Scan<NameValue> Sorted(VortexFile file, bool descending)
    {
        Scan<NameValue> rows = file.Scan<Row>().Select(r => (r.Name, r.Value)).As<NameValue>();
        return descending ? rows.OrderByDescending(r => r.Value) : rows.OrderBy(r => r.Value);
    }

    /// <summary>What the sort reserves at most under <paramref name="budget"/>.</summary>
    private static async Task<long> PeakAsync(string path, bool descending, QueryMemoryBudget budget, string scratch)
    {
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = 1;
            options.MemoryBudget = budget;
            options.ScratchDirectory = scratch;
        });

        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        await foreach (NameValue _ in Sorted(file, descending).ToRecordsAsync(Ct))
        {
        }

        return budget.PeakBytes;
    }

    /// <summary>
    /// Names of a few dozen bytes, values a few thousand share, negative and positive, both zeros, NaN and null among them.
    /// </summary>
    private static Row[] Rows_()
    {
        Row[] rows = new Row[Rows];
        for (int row = 0; row < Rows; row++)
        {
            ulong mix = (ulong)row * 0x9E37_79B9_7F4A_7C15UL;
            double? value = row % 97 == 0 ? null : row % 89 == 0 ? double.NaN : row % 83 == 0 ? (row % 2 == 0 ? 0.0 : -0.0) : ((double)((mix >> 20) % 5_000) / 4) - 625;
            rows[row] = new Row(row, $"name-{(mix >> 30) % 100_000:D6}-{row}", value);
        }

        return rows;
    }

    private static async Task<string> WriteAsync(Row[] rows)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "external-sort");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"rows-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path))
        {
            await writer.WriteAsync<Row>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        return path;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public partial record struct Row(long Id, string Name, double? Value);

    [VortexRecord]
    public partial record struct NameValue(string Name, double? Value);

    [VortexRecord]
    public partial record struct Chained(long Id, int? Number, [VortexColumn(Precision = 28, Scale = 2)] decimal Large);

    [VortexRecord]
    public partial record struct Wide(
        long Id, int? Number, string? Text, [VortexColumn(Precision = 18, Scale = 2)] decimal Price, [VortexColumn(Precision = 28, Scale = 2)] decimal Large, bool Truth, ulong Unsigned);
}
