using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The order of groups: by an aggregate or a key, ascending or descending, nulls last in both
/// directions, NaN after +∞, text bytewise, ties broken by ThenBy and then by the key; a top-k that
/// is the full sort's first k; the same order at every degree; and the order of a result's scan.
/// </summary>
public sealed partial class GroupOrderTests
{
    private const int Rows = 120_000;

    private static readonly string[] Cities = ["Arles", "Brest", "Caen", "Dax", "Évry", "Foix", "Gap", "Hyères", "Ivry"];

    private static readonly double?[] Readings = [double.NaN, -0.0, 0.0, double.PositiveInfinity, double.NegativeInfinity, null, 1.5, -2.5];

    /// <summary>Floats as a column orders them: NaN after +∞, the null last.</summary>
    private static readonly Comparer<double?> Floats = Comparer<double?>.Create((a, b) =>
        a is null || b is null ? (a is null).CompareTo(b is null)
        : double.IsNaN(a.Value) || double.IsNaN(b.Value) ? double.IsNaN(a.Value).CompareTo(double.IsNaN(b.Value))
        : a.Value.CompareTo(b.Value));

    [Fact]
    public async Task GroupsComeInTheOrderOfAnAggregateThenOfTheirKey()
    {
        (Visit[] rows, string path) = await WriteAsync();
        try
        {
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            List<CityDayCount> expected = [.. rows.GroupBy(r => (r.City, r.Day))
                .Select(g => new CityDayCount(g.Key.City, g.Key.Day, g.Count()))
                .OrderByDescending(g => g.Count).ThenBy(g => g.City, StringComparer.Ordinal).ThenBy(g => g.Day)];
            List<CityDayCount> ordered = await ListAsync(file.Scan<Visit>().GroupBy(r => (r.City, r.Day))
                .OrderByDescending(g => g.Count()).Select(g => (g.Key.City, g.Key.Day, g.Count())).As<CityDayCount>());
            Assert.Equal(expected, ordered);

            // The query syntax, with a ThenBy, and a top-k that is the full sort's first ten.
            Vorticity.Aggregation query =
                from r in file.Scan<Visit>()
                group r by (r.City, r.Day) into g
                orderby g.Key.Day descending, g.Count(), g.Key.City
                select (g.Key.City, g.Key.Day, g.Count());
            List<CityDayCount> written = await ListAsync(query.As<CityDayCount>());
            List<CityDayCount> sorted = [.. expected.OrderByDescending(g => g.Day).ThenBy(g => g.Count).ThenBy(g => g.City, StringComparer.Ordinal)];
            Assert.Equal(sorted, written);
            Assert.Equal(
                sorted.Take(10),
                await ListAsync(file.Scan<Visit>().GroupBy(r => (r.City, r.Day))
                    .OrderByDescending(g => g.Key.Day).ThenBy(g => g.Count()).ThenBy(g => g.Key.City).Take(10)
                    .Select(g => (g.Key.City, g.Key.Day, g.Count())).As<CityDayCount>()));
            Assert.Equal(
                sorted.Skip(5).Take(3),
                await ListAsync(file.Scan<Visit>().GroupBy(r => (r.City, r.Day))
                    .OrderByDescending(g => g.Key.Day).ThenBy(g => g.Count()).ThenBy(g => g.Key.City)
                    .Select(g => (g.Key.City, g.Key.Day, g.Count())).Skip(5).Take(3).As<CityDayCount>()));

            // A composite key orders by its components in turn; text bytewise.
            Assert.Equal(
                expected.OrderBy(g => g.City, StringComparer.Ordinal).ThenBy(g => g.Day),
                await ListAsync(file.Scan<Visit>().GroupBy(r => (r.City, r.Day)).OrderBy(g => g.Key).Select(g => (g.Key.City, g.Key.Day, g.Count())).As<CityDayCount>()));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task NullsComeLastAndNaNAfterInfinityInBothDirections()
    {
        (Visit[] rows, string path) = await WriteAsync();
        try
        {
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            List<double?> ascending = await file.Scan<Visit>().GroupBy(r => r.Reading).OrderBy(g => g.Key).Select(g => g.Key).ToListAsync(Ct);
            Assert.Equal([double.NegativeInfinity, -2.5, 0.0, 1.5, double.PositiveInfinity, double.NaN, null], ascending.Select(Zero));
            List<double?> descending = await file.Scan<Visit>().GroupBy(r => r.Reading).OrderByDescending(g => g.Key).Select(g => g.Key).ToListAsync(Ct);
            Assert.Equal([double.NaN, double.PositiveInfinity, 1.5, 0.0, -2.5, double.NegativeInfinity, null], descending.Select(Zero));

            // A null mean is last, ascending and descending.
            List<string> byMean = await file.Scan<Visit>().GroupBy(r => r.City).OrderByDescending(g => g.Average(x => x.Score)).Select(g => g.Key).ToListAsync(Ct);
            Assert.Equal("Ivry", byMean[^1]);
            List<string> byMeanUp = await file.Scan<Visit>().GroupBy(r => r.City).OrderBy(g => g.Average(x => x.Score)).Select(g => g.Key).ToListAsync(Ct);
            Assert.Equal("Ivry", byMeanUp[^1]);
            Assert.Equal(
                rows.Where(r => r.City != "Ivry").GroupBy(r => r.City).OrderBy(g => g.Average(r => r.Score)).Select(g => g.Key),
                byMeanUp.SkipLast(1));

            // An aggregate's floats, thousands of groups to each: the zeros as one, the nulls last in
            // both directions (a maximum skips NaN: of NaNs alone, it is null), ties by key; top-ks
            // that end inside a run of them.
            Comparer<double?> downward = Comparer<double?>.Create((a, b) => a is null || b is null ? Floats.Compare(a, b) : Floats.Compare(b, a));
            List<long> up = [.. rows.GroupBy(r => r.Id).OrderBy(g => Max(g), Floats).ThenBy(g => g.Key).Select(g => g.Key)];
            List<long> down = [.. rows.GroupBy(r => r.Id).OrderBy(g => Max(g), downward).ThenBy(g => g.Key).Select(g => g.Key)];
            foreach (int take in (int[])[100, 40_000, 80_000, 90_000])
            {
                Assert.Equal(up.Take(take), await file.Scan<Visit>().GroupBy(r => r.Id).OrderBy(g => g.Max(r => r.Reading)).Take(take).Select(g => g.Key).ToListAsync(Ct));
                Assert.Equal(down.Take(take), await file.Scan<Visit>().GroupBy(r => r.Id).OrderByDescending(g => g.Max(r => r.Reading)).Take(take).Select(g => g.Key).ToListAsync(Ct));
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task TheOrderIsTheSameAtEveryDegreeAndPastOnePartOfTheSort()
    {
        (Visit[] rows, string path) = await WriteAsync();
        try
        {
            List<long>[] orders = new List<long>[2];
            int[] degrees = [1, 4];
            for (int d = 0; d < degrees.Length; d++)
            {
                await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degrees[d]);
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                orders[d] = await file.Scan<Visit>().GroupBy(r => r.Id).OrderBy(g => g.Count()).Select(g => g.Key).ToListAsync(Ct);
            }

            // More groups than one part of the sort holds: runs sorted apart, then merged.
            Assert.Equal(rows.Select(r => r.Id).Distinct().Count(), orders[0].Count);
            Assert.True(orders[0].Count > 65_536);
            Assert.Equal(rows.GroupBy(r => r.Id).OrderBy(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key), orders[0]);
            Assert.Equal(orders[0], orders[1]);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task ATopKKeepsWhatTheFullSortPutsFirstTiesIncluded()
    {
        Draw[] rows = Draws();
        string path = await WriteAsync(rows);
        try
        {
            // Four counts shared by thousands of groups each: the k-th group ties with thousands of
            // others, which the key alone ranks, read from the index (text, integers) or built (a
            // float's, whose NaN and null the column orders).
            List<string> byName = [.. rows.GroupBy(r => r.Name).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key)];
            List<long> byId = [.. rows.GroupBy(r => r.Id).OrderBy(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key)];
            List<double?> byScore = [.. rows.GroupBy(r => r.Score).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, Floats).Select(g => g.Key)];
            List<string> byMean = [.. rows.GroupBy(r => r.Name).OrderByDescending(g => g.Average(r => r.Value)).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key)];
            List<string> byCountThenMean = [.. rows.GroupBy(r => r.Name)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Average(r => r.Value), Floats).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key)];
            int boundary = rows.GroupBy(r => r.Name).Count(g => g.Count() == 4);
            foreach (int degree in (int[])[1, 4])
            {
                await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                Assert.Equal(byName.Take(100), await file.Scan<Draw>().GroupBy(r => r.Name).OrderByDescending(g => g.Count()).Take(100).Select(g => g.Key).ToListAsync(Ct));

                // Across two counts: those of the first sorted whole, the ties of the second ranked by key.
                Assert.Equal(
                    byName.Skip(boundary - 10).Take(20),
                    await file.Scan<Draw>().GroupBy(r => r.Name).OrderByDescending(g => g.Count()).Select(g => g.Key).Skip(boundary - 10).Take(20).ToListAsync(Ct));
                Assert.Equal(byId.Take(100), await file.Scan<Draw>().GroupBy(r => r.Id).OrderBy(g => g.Count()).Take(100).Select(g => g.Key).ToListAsync(Ct));
                Assert.Equal(byScore.Take(50), await file.Scan<Draw>().GroupBy(r => r.Score).OrderByDescending(g => g.Count()).Take(50).Select(g => g.Key).ToListAsync(Ct));

                // A mean many groups share, null for some: the nulls last.
                Assert.Equal(byMean.Take(100), await file.Scan<Draw>().GroupBy(r => r.Name).OrderByDescending(g => g.Average(r => r.Value)).Take(100).Select(g => g.Key).ToListAsync(Ct));
                Assert.Equal(byMean.TakeLast(30), await file.Scan<Draw>().GroupBy(r => r.Name).OrderByDescending(g => g.Average(r => r.Value)).Select(g => g.Key).Skip(byMean.Count - 30).ToListAsync(Ct));
                Assert.Equal(
                    byCountThenMean.Take(100),
                    await file.Scan<Draw>().GroupBy(r => r.Name).OrderByDescending(g => g.Count()).ThenBy(g => g.Average(r => r.Value)).Take(100).Select(g => g.Key).ToListAsync(Ct));

                // More than the groups: the full sort.
                Assert.Equal(byId, await file.Scan<Draw>().GroupBy(r => r.Id).OrderBy(g => g.Count()).Take(rows.Length).Select(g => g.Key).ToListAsync(Ct));
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <remarks>
    /// In chunks of 2 048 groups, where the engine's are 65 536, over 9 375 names where there were 300 000: four chunks a
    /// top-k of a hundred at four lanes, as before, and one at one lane. Fourteen lanes ranked the same four chunks as four.
    /// </remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ATopKOfManyGroupsRanksItsChunksAtOnceTiesIncluded(int degree)
    {
        // Names seen one to four times: past two chunks of groups, each chunk's first k ranked on a task
        // of its own, then theirs. The k-th group ties with thousands, which the key ranks: the same
        // groups, in the same order, as one ranking of them all.
        Draw[] rows = Draws(9_375);
        string path = await WriteAsync(rows);
        try
        {
            List<string> byName = [.. rows.GroupBy(r => r.Name).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key)];
            List<long> byId = [.. rows.GroupBy(r => r.Id).OrderBy(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key)];
            List<string> byCountThenMean = [.. rows.GroupBy(r => r.Name)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Average(r => r.Value), Floats).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key)];
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Aggregation<string> names = Chunked(file.Scan<Draw>().GroupBy(r => r.Name).OrderByDescending(g => g.Count()).Take(100).Select(g => g.Key));
            Assert.Equal(byName.Take(100), await names.ToListAsync(Ct));
            Assert.Equal(degree > 1, names.Plan.LastTopChunks > 1);
            Assert.Equal(byName.Skip(30).Take(70), await Chunked(file.Scan<Draw>().GroupBy(r => r.Name).OrderByDescending(g => g.Count()).Skip(30).Take(70).Select(g => g.Key)).ToListAsync(Ct));
            Assert.Equal(byId.Take(100), await Chunked(file.Scan<Draw>().GroupBy(r => r.Id).OrderBy(g => g.Count()).Take(100).Select(g => g.Key)).ToListAsync(Ct));
            Assert.Equal(
                byCountThenMean.Take(100),
                await Chunked(file.Scan<Draw>().GroupBy(r => r.Name).OrderByDescending(g => g.Count()).ThenBy(g => g.Average(r => r.Value)).Take(100).Select(g => g.Key)).ToListAsync(Ct));
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        static Aggregation<T> Chunked<T>(Aggregation<T> query)
        {
            query.Plan.TopChunkGroups = 2_048;
            return query;
        }
    }

    [Fact]
    public async Task AFullSortByKeysRanksSignedKeysAndTheNullGroupAsTheColumnDoes()
    {
        // Keys of both signs and a null group, under a count and a sum thousands of groups share: a full sort ranks them by
        // keys of 64 bits, a pass a byte that differs, the last order first (GroupSort.TrySortByKeys), as comparisons do,
        // the null group last. A key of 64 bits with a null group leaves no key past its values: the nulls follow in a pass
        // of their own.
        Comparer<int?> smalls = Comparer<int?>.Create((a, b) => a is null || b is null ? (a is null).CompareTo(b is null) : a.Value.CompareTo(b.Value));
        Comparer<long?> wides = Comparer<long?>.Create((a, b) => a is null || b is null ? (a is null).CompareTo(b is null) : a.Value.CompareTo(b.Value));
        Signed[] rows = new Signed[80_000];
        for (int i = 0; i < rows.Length; i++)
        {
            int? small = i % 9 == 0 ? null : (int)(i * 7_919L % 20_000) - 10_000;
            long? wide = i % 11 == 0 ? null : (i * 7_919L % 30_000 * 1_000_000_007L) * (i % 2 == 0 ? 1 : -1);
            rows[i] = new Signed(small, wide, i % 4);
        }

        string directory = Path.Combine(AppContext.BaseDirectory, "group-orders");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"signed-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        try
        {
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Signed>(path))
            {
                await writer.WriteAsync<Signed>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            Assert.Equal(
                rows.GroupBy(r => r.Small).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, smalls).Select(g => g.Key),
                await file.Scan<Signed>().GroupBy(r => r.Small).OrderByDescending(g => g.Count()).Select(g => g.Key).ToListAsync(Ct));
            Assert.Equal(
                rows.GroupBy(r => r.Small).OrderBy(g => g.Sum(r => r.Value)).ThenBy(g => g.Key, smalls).Select(g => g.Key),
                await file.Scan<Signed>().GroupBy(r => r.Small).OrderBy(g => g.Sum(r => r.Value)).Select(g => g.Key).ToListAsync(Ct));
            Assert.Equal(
                rows.GroupBy(r => r.Small).OrderBy(g => g.Key is null).ThenByDescending(g => g.Key).Select(g => g.Key),
                await file.Scan<Signed>().GroupBy(r => r.Small).OrderByDescending(g => g.Key).Select(g => g.Key).ToListAsync(Ct));
            Assert.Equal(
                rows.GroupBy(r => r.Wide).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, wides).Select(g => g.Key),
                await file.Scan<Signed>().GroupBy(r => r.Wide).OrderByDescending(g => g.Count()).Select(g => g.Key).ToListAsync(Ct));
            Assert.Equal(
                rows.Where(r => r.Wide is not null).GroupBy(r => r.Wide).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, wides).Select(g => g.Key),
                await file.Scan<Signed>().Where(r => r.Wide != null).GroupBy(r => r.Wide).OrderByDescending(g => g.Count()).Select(g => g.Key).ToListAsync(Ct));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// Keys of several columns and results of every type a full sort ranks by 64 bits, nulls among each, against LINQ: a word
    /// of integers, tuples with a text, packed numbers of a decimal's and a uuid's own index, decimals that fit 64 bits
    /// and some that do not, a nullable extreme.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AFullSortRanksKeysOfSeveralColumnsAsTheirColumnsDo(int degree)
    {
        Random random = new Random(17);
        Guid[] uids = [.. Enumerable.Range(0, 200).Select(_ => { byte[] bytes = new byte[16]; random.NextBytes(bytes); return new Guid(bytes, bigEndian: true); })];
        Mixed[] rows = new Mixed[30_000];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new Mixed(
                random.Next(9) == 0 ? null : random.Next(-60, 60),
                random.Next(9) == 0 ? null : random.NextInt64(-40, 40) * 1_000_000_000_007L,
                (short)random.Next(-3, 4),
                random.Next(9) == 0 ? null : $"{(random.Next(2) == 0 ? "a text longer than twelve bytes " : "t")}{random.Next(50)}",
                random.Next(9) == 0 ? null : random.Next(-5_000, 5_000) / 100m,
                random.Next(9) == 0 ? null : (random.Next(4) == 0 ? 1_000_000_000_000_000_000_000m : 1m) * random.Next(-90, 90) / 100m,
                random.Next(9) == 0 ? null : uids[random.Next(uids.Length)],
                random.Next(5) == 0 ? null : random.Next(2) == 0);
        }

        string directory = Path.Combine(AppContext.BaseDirectory, "group-orders");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"mixed-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        try
        {
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Mixed>(path))
            {
                await writer.WriteAsync<Mixed>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Assert.Equal(
                rows.GroupBy(r => (r.Small, r.Wide)).OrderByDescending(g => g.Count())
                    .ThenBy(g => g.Key.Small is null).ThenBy(g => g.Key.Small).ThenBy(g => g.Key.Wide is null).ThenBy(g => g.Key.Wide).Select(g => new SmallWide(g.Key.Small, g.Key.Wide)),
                await file.Scan<Mixed>().GroupBy(r => (r.Small, r.Wide)).OrderByDescending(g => g.Count()).Select(g => (g.Key.Small, g.Key.Wide)).As<SmallWide>().ToRecordsAsync(Ct).ToListAsync(Ct));
            Assert.Equal(
                rows.GroupBy(r => (r.Text, r.Wide)).OrderBy(g => g.Count())
                    .ThenBy(g => g.Key.Text is null).ThenBy(g => g.Key.Text, StringComparer.Ordinal).ThenBy(g => g.Key.Wide is null).ThenBy(g => g.Key.Wide).Select(g => new TextWide(g.Key.Text, g.Key.Wide)),
                await file.Scan<Mixed>().GroupBy(r => (r.Text, r.Wide)).OrderBy(g => g.Count()).Select(g => (g.Key.Text, g.Key.Wide)).As<TextWide>().ToRecordsAsync(Ct).ToListAsync(Ct));
            Assert.Equal(
                rows.GroupBy(r => (r.Amount, r.Uid)).OrderBy(g => g.Count())
                    .ThenBy(g => g.Key.Amount is null).ThenBy(g => g.Key.Amount).ThenBy(g => g.Key.Uid is null).ThenBy(g => g.Key.Uid?.ToString("N"), StringComparer.Ordinal).Select(g => new AmountUid(g.Key.Amount, g.Key.Uid)),
                await file.Scan<Mixed>().GroupBy(r => (r.Amount, r.Uid)).OrderBy(g => g.Count()).Select(g => (g.Key.Amount, g.Key.Uid)).As<AmountUid>().ToRecordsAsync(Ct).ToListAsync(Ct));
            Assert.Equal(
                rows.GroupBy(r => (r.Flag, r.Tiny, r.Large)).OrderBy(g => g.Count())
                    .ThenBy(g => g.Key.Flag is null).ThenBy(g => g.Key.Flag).ThenBy(g => g.Key.Tiny).ThenBy(g => g.Key.Large is null).ThenBy(g => g.Key.Large).Select(g => new FlagTinyLarge(g.Key.Flag, g.Key.Tiny, g.Key.Large)),
                await file.Scan<Mixed>().GroupBy(r => (r.Flag, r.Tiny, r.Large)).OrderBy(g => g.Count()).Select(g => (g.Key.Flag, g.Key.Tiny, g.Key.Large)).As<FlagTinyLarge>().ToRecordsAsync(Ct).ToListAsync(Ct));

            // The key itself, both ways, and a sum and an extreme of it, null where a group holds none.
            Assert.Equal(
                rows.GroupBy(r => r.Large).OrderBy(g => g.Key is null).ThenByDescending(g => g.Key).Select(g => g.Key),
                await file.Scan<Mixed>().GroupBy(r => r.Large).OrderByDescending(g => g.Key).Select(g => g.Key).ToListAsync(Ct));
            Assert.Equal(
                rows.GroupBy(r => r.Uid).OrderByDescending(g => g.Sum(r => r.Amount) ?? 0).ThenBy(g => g.Key is null).ThenBy(g => g.Key?.ToString("N"), StringComparer.Ordinal).Select(g => g.Key),
                await file.Scan<Mixed>().GroupBy(r => r.Uid).OrderByDescending(g => g.Sum(r => r.Amount)).Select(g => g.Key).ToListAsync(Ct));
            Assert.Equal(
                rows.GroupBy(r => (r.Small, r.Text)).OrderBy(g => g.Max(r => r.Wide) is null).ThenByDescending(g => g.Max(r => r.Wide))
                    .ThenBy(g => g.Key.Small is null).ThenBy(g => g.Key.Small).ThenBy(g => g.Key.Text is null).ThenBy(g => g.Key.Text, StringComparer.Ordinal).Select(g => new SmallText(g.Key.Small, g.Key.Text)),
                await file.Scan<Mixed>().GroupBy(r => (r.Small, r.Text)).OrderByDescending(g => g.Max(r => r.Wide)).Select(g => (g.Key.Small, g.Key.Text)).As<SmallText>().ToRecordsAsync(Ct).ToListAsync(Ct));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void AFullSortByKeysItsBudgetRefusesLeavesThePositionsToComparisons()
    {
        // A hundred thousand groups, whose keys and second array of positions, 1.5 MB, a budget of 64 KiB refuses: the sort
        // by keys says so rather than throw, the positions in their first order for comparisons to sort, nothing held of the
        // budget; under one that grants them, the positions come out sorted, the budget given back.
        CancellationToken ct = TestContext.Current.CancellationToken;
        const int Count = 100_000;
        long[] values = new long[Count];
        for (int i = 0; i < Count; i++)
        {
            values[i] = i * 7_919L % Count;
        }

        Block<int> positions = Positions(Count);
        using (TestMemory tight = new TestMemory(Budgets.Of(64 << 10)))
        {
            Assert.False(GroupSort.TrySortByKeys(positions, Count, [ValuesOrder.Over<long>(Copied(values), Count, false, MemoryAccount.Kept)], tight.Account, ct));
            Assert.Equal(Enumerable.Range(0, Count), positions.AsSpan().ToArray());
            Assert.Equal(0, tight.Held);
        }

        using TestMemory ample = new TestMemory(Budgets.Of(64 << 20));
        Assert.True(GroupSort.TrySortByKeys(positions, Count, [ValuesOrder.Over<long>(Copied(values), Count, false, MemoryAccount.Kept)], ample.Account, ct));
        Assert.Equal(Enumerable.Range(0, Count).OrderBy(i => values[i]), positions.AsSpan().ToArray());
        Assert.Equal(0, ample.Held);
    }

    /// <summary>The positions 0 to <paramref name="count"/> less one, in a block of their own.</summary>
    private static Block<int> Positions(int count)
    {
        Block<int> positions = Blocks.Allocate<int>(count);
        for (int i = 0; i < count; i++)
        {
            positions[i] = i;
        }

        return positions;
    }

    /// <summary><paramref name="values"/> copied into a block of their own, which an order of keys takes.</summary>
    private static Block<long> Copied(long[] values)
    {
        Block<long> copy = Blocks.Allocate<long>(values.Length);
        values.CopyTo(copy.AsSpan());
        return copy;
    }

    [Fact]
    public void AnAggregatesNumbersRankAsTheirColumnInBothDirections()
    {
        // Read into the pool for an order, integers and floats rank as keys of 64 bits: the
        // direction folded in, the extremes kept apart, a float's zeros as one and NaN after +∞,
        // a null last whichever the direction.
        Comparer<long?> integers = Comparer<long?>.Create((a, b) => a is null || b is null ? (a is null).CompareTo(b is null) : a.Value.CompareTo(b.Value));
        RanksAs<long>([5, -3, long.MaxValue, long.MinValue, 0, 5, -1, long.MaxValue - 1], Comparer<long>.Default);
        RanksAs<long?>([5, null, long.MaxValue, long.MinValue, 0, null, 5], integers);
        RanksAs<long?>([5, -3, long.MaxValue, long.MinValue, 0, 5], integers);
        double?[] floats =
            [double.NaN, -0.0, 0.0, double.PositiveInfinity, double.NegativeInfinity, null, 1.5, -2.5, double.MaxValue, double.MinValue, double.Epsilon, -double.Epsilon, null, double.NaN, 1.5];
        RanksAs(floats, Floats);
        RanksAs([.. floats.OfType<double>()], Comparer<double>.Create((a, b) => Floats.Compare(a, b)));
    }

    [Fact]
    public async Task AResultsScanIsSortedByItsColumn()
    {
        (Visit[] rows, string path) = await WriteAsync();
        try
        {
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            List<CityDayCount> sorted = await ListAsync(file.Scan<Visit>().GroupBy(r => (r.City, r.Day)).Select(g => (g.Key.City, g.Key.Day, g.Count()))
                .As<CityDayCount>().OrderByDescending(g => g.Count));
            Assert.Equal(
                rows.GroupBy(r => (r.City, r.Day)).Select(g => (long)g.Count()).OrderByDescending(c => c),
                sorted.Select(g => g.Count));

            List<CityReading> readings = await ListAsync(file.Scan<Visit>().Where(r => r.Id < 40).Select(r => (r.City, r.Reading)).As<CityReading>().OrderBy(r => r.Reading));
            Assert.Equal(
                [.. rows.Where(r => r.Id < 40).Select(r => r.Reading).OrderBy(r => r is null ? 2 : double.IsNaN(r.Value) ? 1 : 0).ThenBy(r => r ?? 0).Select(Zero)],
                readings.Select(r => Zero(r.Reading)));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task AStateHasNoOrder()
    {
        (_, string path) = await WriteAsync();
        try
        {
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            Assert.Throws<ArgumentException>(() => file.Scan<Visit>().GroupBy(r => r.City).OrderBy(g => g.Aggregate<long, UnitsTotal, long>(x => x.Id)));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A zero whatever its sign, which an order holds equal.</summary>
    private static double? Zero(double? value) => value == 0 ? 0.0 : value;

    /// <summary>
    /// Positions ranked by the order of <paramref name="values"/> read into the pool, as
    /// <paramref name="ascending"/> ranks them, and reversed with the nulls still last; and a top-k
    /// of each size split, as a full sort would, between what comes before its last and what ties
    /// with it.
    /// </summary>
    private static void RanksAs<T>(T[] values, Comparer<T> ascending)
    {
        foreach (bool descending in (bool[])[false, true])
        {
            Comparer<T> expected = descending ? Comparer<T>.Create((a, b) => a is null || b is null ? ascending.Compare(a, b) : ascending.Compare(b, a)) : ascending;
            int[] ranked = [.. Enumerable.Range(0, values.Length).OrderBy(i => values[i], expected)];
            Block<long> keys = ValuesOrder.Rent<T>(MemoryAccount.Kept, values.Length);
            values.CopyTo(ValuesOrder.Values<T>(keys, values.Length));
            ColumnOrder order = ValuesOrder.Over<T>(keys, values.Length, descending, MemoryAccount.Kept);
            try
            {
                int[] sorted = [.. Enumerable.Range(0, values.Length)];
                Array.Sort(sorted, (a, b) => order.Compare(a, b) is int c && c != 0 ? c : a.CompareTo(b));
                Assert.Equal(ranked, sorted);
                for (int keep = 1; keep < values.Length; keep++)
                {
                    Block<int> held = Positions(values.Length);
                    (int before, int tied) = order.TopTied(held, values.Length, keep, MemoryAccount.Kept, Ct);
                    int[] positions = held.AsSpan().ToArray();
                    T last = values[ranked[keep - 1]];
                    Assert.Equal(values.Count(v => expected.Compare(v, last) < 0), before);
                    Assert.Equal(values.Count(v => expected.Compare(v, last) == 0), tied);
                    Assert.All(positions[..before], p => Assert.True(expected.Compare(values[p], last) < 0));
                    Assert.All(positions[before..(before + tied)], p => Assert.Equal(0, expected.Compare(values[p], last)));
                }
            }
            finally
            {
                order.Release();
            }
        }
    }

    /// <summary>The maximum of a group's readings as the aggregate takes it: NaN skipped, null when nothing is left.</summary>
    private static double? Max(IEnumerable<Visit> group) =>
        group.Where(r => r.Reading is double value && !double.IsNaN(value)).Max(r => r.Reading);

    /// <summary>
    /// <paramref name="names"/> names seen one to four times each, scattered: a count each shares with
    /// thousands. A score per name, NaN or null for some, which 8 names share; a value whose mean many
    /// share, null for a seventh of the names.
    /// </summary>
    private static Draw[] Draws(int names = 40_000)
    {
        List<Draw> rows = [];
        for (int n = 0; n < names; n++)
        {
            int repeats = 1 + (int)((uint)(n * 2_654_435_761u) >> 30);
            int bucket = n % 5_000;
            double? score = bucket == 7 ? double.NaN : bucket == 11 ? null : bucket * 0.5;
            for (int r = 0; r < repeats; r++)
            {
                rows.Add(new Draw($"name-{(n * 7_919) % names:x5}-{n}", n, score, n % 7 == 0 ? null : (n % 13) + (r % 2)));
            }
        }

        Draw[] draws = [.. rows];
        new Random(42).Shuffle(draws);
        return draws;
    }

    private static async Task<string> WriteAsync(Draw[] rows)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "group-orders");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"draws-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Draw>(path))
        {
            await writer.WriteAsync<Draw>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        return path;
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

    private static async Task<(Visit[] Rows, string Path)> WriteAsync()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "group-orders");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"visits-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        Visit[] rows = new Visit[Rows];
        for (int row = 0; row < Rows; row++)
        {
            string city = Cities[row / 5 % Cities.Length];

            // Ivry scores nothing: its mean is null.
            rows[row] = new Visit(city, row % 37, Readings[row % Readings.Length], city == "Ivry" ? null : row % 97, row % 90_000);
        }

        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Visit>(path))
        {
            await writer.WriteAsync<Visit>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        return (rows, path);
    }

    [VortexRecord]
    public partial record struct Visit(string City, int Day, double? Reading, double? Score, long Id);

    [VortexRecord]
    public partial record struct CityDayCount(string City, int Day, long Count);

    [VortexRecord]
    public partial record struct CityReading(string City, double? Reading);

    [VortexRecord]
    public partial record struct Draw(string Name, long Id, double? Score, int? Value);

    [VortexRecord]
    public partial record struct Mixed(
        int? Small,
        long? Wide,
        short Tiny,
        string? Text,
        [VortexColumn(Precision = 12, Scale = 2)] decimal? Amount,
        [VortexColumn(Precision = 28, Scale = 2)] decimal? Large,
        Guid? Uid,
        bool? Flag);

    [VortexRecord]
    public partial record struct SmallWide(int? Small, long? Wide);

    [VortexRecord]
    public partial record struct TextWide(string? Text, long? Wide);

    [VortexRecord]
    public partial record struct AmountUid([VortexColumn(Precision = 12, Scale = 2)] decimal? Amount, Guid? Uid);

    [VortexRecord]
    public partial record struct FlagTinyLarge(bool? Flag, short Tiny, [VortexColumn(Precision = 28, Scale = 2)] decimal? Large);

    [VortexRecord]
    public partial record struct SmallText(int? Small, string? Text);

    [VortexRecord]
    public partial record struct Signed(int? Small, long? Wide, long Value);
}
