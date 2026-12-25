using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// An integer key the file statistics bound to a few thousand values is grouped through a table
/// from the value to its group, a value hashed once: the groups .NET makes, negative values and
/// nulls included, at every degree; a keep renumbers the table with the groups.
/// </summary>
public sealed partial class DirectGroupKeysTests
{
    private const int Rows = 120_000;

    private static readonly DTypeArena Types = new DTypeArena();

    [Fact]
    public void ATableOfGroupsFollowsTheGroupsAKeepRenumbers()
    {
        GroupKeys keys = new FixedKeys<int>(Shape(VortexType.Int32), sorted: false, new KeyBounds(-5, 5));
        AssertGroupedAs(keys, [3, -5, 3, 0, 5, -5], [0, 1, 0, 2, 3, 1]);

        // The groups of -5 and 5 kept, numbered 0 and 1: the table forgets 3 and 0.
        keys.Keep([1, 3]);
        AssertGroupedAs(keys, [5, -5, 0, 3, 5], [1, 0, 2, 3, 1]);

        // A value past the bounds, which exact statistics never give, is grouped by the index alone.
        AssertGroupedAs(keys, [9, 5, 9, -6], [4, 1, 4, 5]);
        Assert.Equal(6, keys.Count);
    }

    // A span numbered whole: each value's group is its number from the start, a value past the bounds a
    // group past the span; the values no row met are dropped once the rows are folded, the others kept in
    // their order, and the keys number values as they first come from then on.
    [Fact]
    public void ASpanNumberedWholeDropsTheValuesNoRowMet()
    {
        GroupKeys keys = new FixedKeys<int>(Shape(VortexType.Int32), sorted: false, new KeyBounds(-5, 5));
        Assert.True(keys.NumberWhole(groupBytes: 16));
        AssertGroupedAs(keys, [3, -5, 3, 0, 5, -5], [8, 0, 8, 5, 10, 0]);
        AssertGroupedAs(keys, [9, 0], [11, 5]);
        Assert.Equal(12, keys.Count);

        Block<int> met = keys.Met(out int count);
        Assert.Equal([0, 5, 8, 10, 11], met.AsSpan(0, count).ToArray());
        keys.Keep(met.AsSpan(0, count));
        Blocks.Return(met);
        AssertGroupedAs(keys, [5, 1, -5, 9], [3, 5, 0, 4]);
        Assert.Equal(6, keys.Count);
        Assert.True(keys.Met(out _).IsDefault);
    }

    // Every value of a span numbered whole met, a row's group is its number with no page read, a value past
    // the bounds left for the lookup, in vectors and then row by row; nothing is dropped. A span whose
    // groups would not fit the private cache is numbered as values come.
    [Fact]
    public void ASpanMetWholeNumbersItsRowsByTheirValue()
    {
        GroupKeys keys = new FixedKeys<int>(Shape(VortexType.Int32), sorted: false, new KeyBounds(100, 163));
        Assert.True(keys.NumberWhole(groupBytes: 16));
        AssertGroupedAs(keys, [.. Enumerable.Range(100, 64)], [.. Enumerable.Range(0, 64)]);
        int[] values = [.. Enumerable.Range(0, 37).Select(i => i == 20 ? 99 : i == 33 ? 500 : 100 + (i * 7 % 64))];
        AssertGroupedAs(keys, values, [.. values.Select(value => value == 99 ? 64 : value == 500 ? 65 : value - 100)]);
        Assert.True(keys.Met(out _).IsDefault);

        GroupKeys wide = new FixedKeys<int>(Shape(VortexType.Int32), sorted: false, new KeyBounds(0, (1 << 16) - 1));
        Assert.True(((FixedKeys<int>)wide).ByValue);
        Assert.False(wide.NumberWhole(groupBytes: 16));
    }

    // A span numbered whole between two batches: each group's new number is its value's, a null's and a value past the
    // bounds after the span, still found there; the values no row met are dropped, and a key numbered so twice is not.
    [Fact]
    public void ASpanNumberedWholeOnceGroupsAreMadeMovesThemToTheirNumbers()
    {
        FixedKeys<int> keys = new FixedKeys<int>(Shape(VortexType.Int32), sorted: false, new KeyBounds(-5, 5));
        AssertGroupedAs(keys, [3, -5, 9, 0], [0, 1, 2, 3]);
        Assert.Equal(4, keys.NullGroup());

        Assert.True(keys.TryNumberDense(out Block<int> numbers));
        Assert.Equal([8, 0, 11, 5, 12], numbers.AsSpan(0, 5).ToArray());
        Blocks.Return(numbers);
        Assert.Equal((13, 5), (keys.Count, keys.MetGroups));
        Assert.Equal(12, keys.NullGroup());
        AssertGroupedAs(keys, [9, 3, 1, -5, 20, 0], [11, 8, 6, 0, 13, 5]);
        Assert.False(keys.TryNumberDense(out _));

        Block<int> met = keys.Met(out int count);
        Assert.Equal([0, 5, 6, 8, 11, 12, 13], met.AsSpan(0, count).ToArray());
        keys.Keep(met.AsSpan(0, count));
        Blocks.Return(met);
        AssertGroupedAs(keys, [20, 9, 1, 3, 2], [6, 4, 2, 3, 7]);
        Assert.Equal(5, keys.NullGroup());
    }

    // A span of ten pages numbered whole, then its unmet values dropped while rows still come, as a lane that keeps its table
    // under pressure does: its pages given back start where they did before, and are read from there until made again. The
    // values kept are found under their ranks, the others numbered as they come.
    [Fact]
    public void ASpanNumberedWholeIsFollowedByPagesMadeAgain()
    {
        const int Span = 40_000;
        FixedKeys<int> keys = new FixedKeys<int>(Shape(VortexType.Int32), sorted: false, new KeyBounds(0, Span - 1), probeAhead: 0);
        int[] odd = [.. Enumerable.Range(0, Span / 2).Select(i => (2 * i) + 1)];
        new Random(3).Shuffle(odd);
        AssertGroupedAs(keys, odd, [.. Enumerable.Range(0, odd.Length)]);

        // Met once more, so that the next rows are looked for in the pages before they are taken for new values.
        AssertGroupedAs(keys, odd, [.. Enumerable.Range(0, odd.Length)]);
        Assert.True(keys.TryNumberDense(out Block<int> numbers));
        Blocks.Return(numbers);
        Block<int> met = keys.Met(out int count);
        keys.Keep(met.AsSpan(0, count));
        Blocks.Return(met);
        Assert.Equal(odd.Length, keys.Count);

        AssertGroupedAs(keys, odd, [.. odd.Select(value => value / 2)]);
        int[] even = [.. Enumerable.Range(0, Span / 2).Select(i => 2 * i)];
        AssertGroupedAs(keys, even, [.. Enumerable.Range(odd.Length, even.Length)]);
    }

    // Two lanes that number one span whole, each with a null and a value past the bounds: the second's groups past the span are
    // found in the first's by their keys, its values are met there under the same numbers, a run of words at a time, and the
    // groups kept are those either lane met.
    [Fact]
    public void ASpanTwoLanesNumberIsMergedByItsNumbers()
    {
        FixedKeys<int>[] lanes = [new FixedKeys<int>(Shape(VortexType.Int32), sorted: false, new KeyBounds(0, 199)), new FixedKeys<int>(Shape(VortexType.Int32), sorted: false, new KeyBounds(0, 199))];
        int[][] values = [[3, 70, 500, 199, 64], [70, 0, 600, 130, 500, 63]];
        for (int lane = 0; lane < 2; lane++)
        {
            Assert.False(lanes[lane].HoldsSpan);
            AssertGroupedAs(lanes[lane], values[lane], [.. Enumerable.Range(0, values[lane].Length)]);
            Assert.Equal(values[lane].Length, lanes[lane].NullGroup());
            Assert.True(lanes[lane].TryNumberDense(out Block<int> moved));
            Blocks.Return(moved);
            Assert.True(lanes[lane].HoldsSpan);
        }

        int[] numbers = new int[256];
        Assert.Equal(2, lanes[0].TakeMet(lanes[1], 1, 2, numbers) + 1);
        Assert.Equal(70, numbers[0]);
        Assert.Equal(2, lanes[0].TakeMet(lanes[1], 0, 1, numbers));
        Assert.Equal([0, 63], numbers[..2]);
        Assert.Equal(1, lanes[0].TakeMet(lanes[1], 2, 5, numbers));
        Assert.Equal(130, numbers[0]);

        // The first's groups past the span: 500, then its null; the second's: 600, 500, then its null.
        lanes[0].TakeRest(lanes[1], out int[] groups, out int[] into);
        Assert.Equal([200, 201, 202], groups);
        Assert.Equal([202, 200, 201], into);

        Assert.Equal(10, lanes[0].MetGroups);
        Block<int> met = lanes[0].Met(out int count);
        Assert.Equal([0, 3, 63, 64, 70, 130, 199, 200, 201, 202], met.AsSpan(0, count).ToArray());
        lanes[0].Keep(met.AsSpan(0, count));
        Blocks.Return(met);
        Assert.False(lanes[0].HoldsSpan);
        AssertGroupedAs(lanes[0], [600, 130, 0, 199, 500, 63, 1], [9, 5, 0, 6, 7, 2, 10]);
        Assert.Equal(8, lanes[0].NullGroup());
    }

    // 600 000 rows over a span of 300 000 values, a null in seventeen among them, on lanes that each number the span whole: the
    // groups merged number by number, delivered by runs of the span as they are merged, or whole under an order, are those
    // of one lane that hashes nothing either and numbers them as they come; under a filter on the groups too, and with a
    // reader that leaves after its first batch. What the query held of its budget is given back each time.
    [Fact]
    public async Task LanesThatNumberOneSpanWholeAnswerAsOneThatDoesNot()
    {
        Random random = new Random(11);
        DenseReading[] rows = new DenseReading[600_000];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new DenseReading(random.Next(17) == 0 ? null : random.Next(300_000), 0, random.Next(-1_000, 1_000), random.NextDouble());
        }

        string path = await WriteAsync(rows);
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(1L << 30);
            Dictionary<string, List<DenseTotal>> expected = [];
            foreach (int degree in (int[])[1, 2, 4])
            {
                await using VortexSession session = VortexSession.Create(options =>
                {
                    options.MaxDegreeOfParallelism = degree;
                    options.MemoryBudget = budget;
                });
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                foreach (bool whole in degree == 1 ? (bool[])[false, true] : [true])
                {
                    foreach (string shape in (string[])["any", "kept", "by key", "by key down", "by sum"])
                    {
                        GroupedScan<DenseReading, Sym<int?>> groups = file.Scan<DenseReading>().GroupBy(r => r.Dense);
                        Vorticity.Aggregation totals = shape switch
                        {
                            "kept" => Totals(groups.Where(g => g.Count() > 2)),
                            "by key" => Ordered(groups.OrderBy(g => g.Key)),
                            "by key down" => Ordered(groups.OrderByDescending(g => g.Key)),
                            "by sum" => Ordered(groups.OrderByDescending(g => g.Sum(r => r.Value))),
                            _ => Totals(groups),
                        };
                        totals.Plan.NumberWhole = whole;
                        AggregationPartition[] lanes = [];
                        totals.Plan.Watch = partitions => lanes = partitions;
                        List<DenseTotal> read = await ListAsync(totals.As<DenseTotal>());
                        Assert.Equal(whole, Array.Exists(lanes, lane => lane.NumberedDense));
                        Assert.Equal(0, budget.ReservedBytes);
                        if (!shape.StartsWith("by", StringComparison.Ordinal))
                        {
                            read = [.. read.OrderBy(t => t.Dense ?? -1)];
                        }

                        if (expected.TryAdd(shape, read))
                        {
                            Assert.False(whole);
                            continue;
                        }

                        Assert.Equal(expected[shape], read);
                    }
                }

                await foreach (SparseTotal first in file.Scan<DenseReading>().GroupBy(r => r.Dense).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))).As<SparseTotal>().ToRecordsAsync(Ct))
                {
                    Assert.True(first.Count > 0);
                    break;
                }

                Assert.Equal(0, budget.ReservedBytes);
            }

            Assert.Equal(rows.GroupBy(r => r.Dense).Count(), expected["any"].Count);
            Assert.Equal(expected["any"].Where(t => t.Dense is not null).Append(expected["any"][0]), expected["by key"]);
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        static Vorticity.Aggregation Totals(GroupedScan<DenseReading, Sym<int?>> groups) =>
            groups.Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Min(r => r.Value), g.Max(r => r.Price), g.Average(r => r.Price)));

        static Vorticity.Aggregation Ordered(OrderedGroupedScan<DenseReading, Sym<int?>> groups) =>
            groups.Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Min(r => r.Value), g.Max(r => r.Price), g.Average(r => r.Price)));
    }

    // Lanes that number one span whole, a value in five on no row, and the query turned to the core as the first of them runs
    // out of rows: the others end while those that did are merged, and none brings the values no row met. Asked thirty times,
    // the lanes ending in another order each: about half of them held such values when a lane was merged as it ended. And a
    // lane told ended holds the groups of its rows no more: the one that merges it gives back all it holds.
    [Fact]
    public async Task LanesThatEndWhileOthersAreMergedBringOnlyTheValuesMet()
    {
        Random random = new Random(12);
        DenseReading[] rows = new DenseReading[600_000];
        for (int i = 0; i < rows.Length; i++)
        {
            int key = random.Next(60_000);
            rows[i] = new DenseReading(key % 5 == 3 ? key - 1 : key, 0, random.Next(-1_000, 1_000), random.NextDouble());
        }

        string path = await WriteAsync(rows);
        try
        {
            SparseTotal[] expected = [.. rows.GroupBy(r => r.Dense).Select(g => new SparseTotal(g.Key, g.Count(), g.Sum(r => r.Value))).OrderBy(t => t.Sparse)];
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 4);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            for (int round = 0; round < 30; round++)
            {
                Vorticity.Aggregation totals = file.Scan<DenseReading>().GroupBy(r => r.Dense).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value)));
                totals.Plan.Core = false;
                totals.Plan.CoreUnderPressure = true;
                AggregationPartition[] lanes = [];
                totals.Plan.Watch = partitions => Volatile.Write(ref lanes, partitions);
                bool held = false;
                using CancellationTokenSource read = new CancellationTokenSource();
                Thread turning = new Thread(() =>
                {
                    while (!read.IsCancellationRequested && !Array.Exists(Volatile.Read(ref lanes), lane => lane.HasEnded))
                    {
                        Thread.SpinWait(20);
                    }

                    // Asked for, the core is made, and every lane that ends from then on merges its table with the others'.
                    _ = Array.Find(Volatile.Read(ref lanes), lane => lane.Pressure is not null)?.Pressure!.Core;
                    while (!read.IsCancellationRequested)
                    {
                        held |= Array.Exists(Volatile.Read(ref lanes), lane => lane.HasEnded && lane.HoldsRowGroups);
                        Thread.SpinWait(20);
                    }
                });
                turning.Start();
                List<SparseTotal> answer;
                try
                {
                    answer = await ListAsync(totals.As<SparseTotal>());
                }
                finally
                {
                    await read.CancelAsync();
                    turning.Join();
                }

                Assert.Equal(expected, answer.OrderBy(t => t.Sparse));
                Assert.False(held);
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // 400 000 rows over a span of 300 000 values, past the private cache, a null in seventeen among them: a lane alone numbers
    // the span whole once its first rows say it is dense, and answers as one that never does, on states of each kind a record
    // holds. Not under a filter, which its first rows do not foretell, nor on twenty thousand values spread over the span.
    [Fact]
    public async Task ADenseSpanIsNumberedWholeOnceItsFirstRowsSaySo()
    {
        Random random = new Random(97);
        int[] few = [.. Enumerable.Range(0, 20_000).Select(_ => random.Next(300_000))];
        (few[0], few[1]) = (0, 299_999);
        DenseReading[] rows = new DenseReading[400_000];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new DenseReading(random.Next(17) == 0 ? null : random.Next(300_000), few[i % few.Length], random.Next(-1_000, 1_000), random.NextDouble());
        }

        string path = await WriteAsync(rows);
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 1);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            foreach (bool filtered in (bool[])[false, true])
            {
                List<DenseTotal>[] answers = new List<DenseTotal>[2];
                for (int whole = 0; whole < 2; whole++)
                {
                    Scan<DenseReading> scan = filtered ? file.Scan<DenseReading>().Where(r => r.Value > 0) : file.Scan<DenseReading>();
                    Vorticity.Aggregation grouped = scan.GroupBy(r => r.Dense)
                        .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Min(r => r.Value), g.Max(r => r.Price), g.Average(r => r.Value)));
                    grouped.Plan.NumberWhole = whole == 1;
                    AggregationPartition[] lanes = [];
                    grouped.Plan.Watch = partitions => lanes = partitions;
                    answers[whole] = [.. (await ListAsync(grouped.As<DenseTotal>())).OrderBy(t => t.Dense ?? -1)];
                    Assert.Equal(whole == 1 && !filtered, lanes.Single().NumberedDense);
                }

                Assert.Equal(answers[0], answers[1]);
                Assert.Equal(
                    rows.Where(r => !filtered || r.Value > 0).GroupBy(r => r.Dense).Select(g => (g.Key, (long)g.Count(), g.Sum(r => r.Value))).OrderBy(t => t.Key ?? -1),
                    answers[1].Select(t => (t.Dense, t.Count, t.Sum)));
            }

            Vorticity.Aggregation sparse = file.Scan<DenseReading>().GroupBy(r => r.Few).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value)));
            AggregationPartition[] watched = [];
            sparse.Plan.Watch = partitions => watched = partitions;
            Assert.Equal(few.Distinct().Count(), (await ListAsync(sparse.As<Total>())).Count);
            Assert.False(watched.Single().NumberedDense);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // A span numbered whole whose rows meet one value in three, a null in thirteen among them, under a filter
    // and not: the groups .NET makes at every degree, as numbering values as they come makes them.
    [Theory]
    [InlineData(1, true)]
    [InlineData(4, true)]
    [InlineData(4, false)]
    public async Task ASpanNumberedWholeGroupsAsTheRowsDo(int degree, bool whole)
    {
        Reading[] rows = Readings();
        string path = await WriteAsync(rows);
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            foreach (bool filtered in (bool[])[false, true])
            {
                Scan<Reading> scan = filtered ? file.Scan<Reading>().Where(r => r.Value > 3) : file.Scan<Reading>();
                Vorticity.Aggregation grouped = scan.GroupBy(r => r.Sparse).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value)));
                grouped.Plan.NumberWhole = whole;
                List<SparseTotal> totals = await ListAsync(grouped.As<SparseTotal>());
                Assert.Equal(
                    rows.Where(r => !filtered || r.Value > 3).GroupBy(r => r.Sparse).Select(g => new SparseTotal(g.Key, g.Count(), g.Sum(r => r.Value)))
                        .OrderBy(t => t.Sparse ?? int.MinValue),
                    totals.OrderBy(t => t.Sparse ?? int.MinValue));
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ABoundedKeyGroupsAsTheRowsDo(int degree)
    {
        Reading[] rows = Readings();
        string path = await WriteAsync(rows);
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Assert.True(file.HasFileStatistics);

            List<Total> bySmall = await ListAsync(file.Scan<Reading>().GroupBy(r => r.Small).OrderBy(g => g.Key)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))).As<Total>());
            Assert.Equal(
                rows.GroupBy(r => r.Small).OrderBy(g => g.Key).Select(g => new Total(g.Key, g.Count(), g.Sum(r => r.Value))),
                bySmall);

            // Nulls in the key, and unsigned values; under a filter of rows.
            List<MaybeTotal> byMaybe = await ListAsync(file.Scan<Reading>().Where(r => r.Value > 3).GroupBy(r => r.Maybe).OrderBy(g => g.Key)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))).As<MaybeTotal>());
            Assert.Equal(
                rows.Where(r => r.Value > 3).GroupBy(r => r.Maybe).OrderBy(g => g.Key is null).ThenBy(g => g.Key)
                    .Select(g => new MaybeTotal(g.Key, g.Count(), g.Sum(r => r.Value))),
                byMaybe);
            List<UnsignedTotal> byUnsigned = await ListAsync(file.Scan<Reading>().GroupBy(r => r.Unsigned).OrderBy(g => g.Key)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))).As<UnsignedTotal>());
            Assert.Equal(
                rows.GroupBy(r => r.Unsigned).OrderBy(g => g.Key).Select(g => new UnsignedTotal(g.Key, g.Count(), g.Sum(r => r.Value))),
                byUnsigned);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void AssertGroupedAs(GroupKeys keys, int[] values, int[] groups)
    {
        CanonicalArena batch = new CanonicalArena();
        DType dtype = Types.Primitive(PType.I32, Nullability.NonNullable);
        VortexBuffer buffer = batch.Allocate(values.Length * sizeof(int), sizeof(int), out Span<byte> bytes);
        values.AsSpan().CopyTo(MemoryMarshal.Cast<byte, int>(bytes));
        int node = batch.AddPrimitive(dtype, values.Length, Validity.NonNullable, PType.I32, buffer);
        Block<int> block = Blocks.Allocate<int>(values.Length);

        Assert.False(keys.Assign(batch, [node], values.Length, [], block, new GroupRanges()));

        // Reset once read: its buffers are pointers the collector does not follow, and dropped before, the arena could be
        // taken while the keys read it, its blocks given to another arena.
        batch.Reset();
        int[] rowGroups = block.AsSpan().ToArray();
        Assert.Equal(groups, rowGroups);
        Func<int, int> key = keys.Reader<int>(0);
        Assert.Equal(values, rowGroups.Select(group => key(group)));
    }

    private static ColumnShape Shape(VortexType type) =>
        new ColumnShape(new ColumnSym(Expr.Field("k"), type, null, null, -1, []));

    /// <summary>Keys scattered over a few hundred values: negative ones, nullable ones, unsigned ones, one value in three of their span.</summary>
    private static Reading[] Readings()
    {
        Reading[] rows = new Reading[Rows];
        for (int row = 0; row < Rows; row++)
        {
            int scattered = (int)((uint)(row * 2_654_435_761u) >> 23);
            rows[row] = new Reading(
                scattered - 256,
                scattered % 9 == 0 ? null : (short)(scattered % 40 - 20),
                (uint)(scattered % 300) + 4_000_000_000u,
                row % 7,
                row % 13 == 0 ? null : (scattered % 200 * 3) - 300);
        }

        return rows;
    }

    private static async Task<List<T>> ListAsync<T>(Scan<T> scan)
        where T : IVortexRecord<T>
    {
        List<T> rows = [];
        await foreach (T row in scan.ToRecordsAsync(Ct))
        {
            rows.Add(row);
        }

        return rows;
    }

    private static async Task<string> WriteAsync<T>(T[] rows)
        where T : IVortexRecord<T>
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "direct-keys");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"readings-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<T>(path))
        {
            await writer.WriteAsync<T>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        return path;
    }

    [VortexRecord]
    public partial record struct Reading(int Small, short? Maybe, uint Unsigned, long Value, int? Sparse);

    [VortexRecord]
    public partial record struct DenseReading(int? Dense, int Few, long Value, double Price);

    [VortexRecord]
    public partial record struct DenseTotal(int? Dense, long Count, long Sum, long Least, double Most, double? Mean);

    [VortexRecord]
    public partial record struct SparseTotal(int? Sparse, long Count, long Sum);

    [VortexRecord]
    public partial record struct Total(int Small, long Count, long Sum);

    [VortexRecord]
    public partial record struct MaybeTotal(short? Maybe, long Count, long Sum);

    [VortexRecord]
    public partial record struct UnsignedTotal(uint Unsigned, long Count, long Sum);
}
