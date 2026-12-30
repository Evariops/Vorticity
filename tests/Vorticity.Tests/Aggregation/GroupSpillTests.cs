using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The spill of the lanes' tables: a group by whose budget cannot hold its lanes' tables, on keys or
/// states the core cannot take (a text, a composite holding one, a text's extremes, distinct counts),
/// writes each table to the scratch when the budget holds it no more, then reads the runs back part by
/// part, exact, every reservation and every file given back; and a key of six columns as its tuple, which
/// the core takes and spills by its parts. Budgets are set against the result: what one lane holds once it
/// has met every row.
/// </summary>
[Collection(nameof(CorePressureCollection))]
[Trait("Category", "RunsAlone")]
public sealed partial class GroupSpillTests : IClassFixture<GroupSpillTests.Shared>
{
    private const int Rows = 1_200_000;

    /// <summary>What the rows of the theories share: see <see cref="SharedAsync"/>.</summary>
    private static readonly ConcurrentDictionary<string, Lazy<Task<object>>> s_shared = new(StringComparer.Ordinal);

    public static TheoryData<int, int> Budgets => new TheoryData<int, int>
    {
        { 1, 200 },
        { 1, 50 },
        { 1, 10 },
        { 4, 50 },
        { 4, 10 },
        { 14, 50 },
        { 14, 10 },
    };

    [Theory]
    [MemberData(nameof(Budgets))]
    public async Task ATextKeySpillsAndEndsExact(int degree, int percent)
    {
        await ExactAsync(degree, percent, "names", Names, (NameTotal total) => total.Name, await NameTotalsAsync());
    }

    [Theory]
    [MemberData(nameof(Budgets))]
    public async Task ATextAndAnIntegerSpillAndEndExact(int degree, int percent)
    {
        Dictionary<(string, int), PairTotal> expected = await SharedAsync("names and smalls", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => (r.Name, r.Small))
                .ToDictionary(g => g.Key, g => new PairTotal(g.Key.Name, g.Key.Small, g.Count(), g.Sum(r => r.Value)));
        });
        AggregationRun run = await ExactAsync(
            degree,
            percent,
            "names and smalls",
            file => file.Scan<Row>().GroupBy(r => (r.Name, r.Small)).Select(g => (g.Key.Name, g.Key.Small, g.Count(), g.Sum(x => x.Value))),
            (PairTotal total) => (total.Name, total.Small),
            expected);

        // An emptied table that kept its arrays left the budget no room for the next: 64 rows a run, 16,600 of them.
        Assert.True(run.SpilledRuns < 1_000, $"{run.SpilledRuns:N0} runs written");
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(4, 50)]
    [InlineData(14, 10)]
    public async Task AKeyOfSixPartsSpillsAndEndsExact(int degree, int percent)
    {
        // Two texts and four integers, their numbers in a word of 256 bits: each part's values written
        // by its index, the words packed again as the runs are read back.
        await ExactAsync(
            degree,
            percent,
            "six columns as parts",
            file =>
            {
                Vorticity.Aggregation grouped = SixColumns(file);
                grouped.Plan.Tuples = false;
                return grouped;
            },
            (SixCount count) => (count.Name, count.Key, count.Small, count.Text, count.Wide, count.Value),
            await SixCountsAsync());
    }

    [Theory]
    [InlineData(1, 200)]
    [InlineData(1, 10)]
    [InlineData(4, 50)]
    [InlineData(14, 10)]
    public async Task AKeyOfSixValuesSpillsAsItsTuplesAndEndsExact(int degree, int percent)
    {
        // The same six columns as the tuple of their values, a key of 64 bytes the core takes: the governor
        // turns to the core, whose parts go to the scratch and come back.
        AggregationRun run = await ExactAsync(
            degree,
            percent,
            "six columns",
            SixColumns,
            (SixCount count) => (count.Name, count.Key, count.Small, count.Text, count.Wide, count.Value),
            await SixCountsAsync());
        if (percent <= 50)
        {
            Assert.NotNull(run.Core);
        }
    }

    /// <summary>A count by six columns: two texts and four integers.</summary>
    private static Vorticity.Aggregation SixColumns(VortexFile file) =>
        file.Scan<Row>().GroupBy(r => (r.Name, r.Key, r.Small, r.Text, r.Wide, r.Value)).Select(g => (g.Key.Name, g.Key.Key, g.Key.Small, g.Key.Text, g.Key.Wide, g.Key.Value, g.Count()));

    /// <summary>The counts by the six columns, from the rows, worked out once for the class.</summary>
    private static Task<Dictionary<(string, int, int, string, int, long), SixCount>> SixCountsAsync() => SharedAsync("six columns", async () =>
    {
        (_, Row[] rows) = await Fixture.Async;
        return rows.GroupBy(r => (r.Name, r.Key, r.Small, r.Text, r.Wide, r.Value))
            .ToDictionary(g => g.Key, g => new SixCount(g.Key.Name, g.Key.Key, g.Key.Small, g.Key.Text, g.Key.Wide, g.Key.Value, g.Count()));
    });

    // A key of each kind of index, a column of it null now and then, spilled under a tenth of its peak: an index writes its null
    // group once among the groups of a run and reads it back at its place, and a part of a packed key its values once
    // (d12e6f70, found with a text's nulls the data had not). Each scenario checks the index its plan makes, so that each kind
    // keeps one.

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ANullableIntegerKeySpillsAndEndsExact(int degree)
    {
        Dictionary<ValueTuple<int?>, MaybeKeyTotal> expected = await SharedAsync("maybe keys", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => r.MaybeKey).ToDictionary(g => ValueTuple.Create(g.Key), g => new MaybeKeyTotal(g.Key, g.Count(), g.Sum(r => r.Value)));
        });
        await ExactAsync(
            degree,
            10,
            "maybe keys",
            file => Indexed(file.Scan<Row>().GroupBy(r => r.MaybeKey).Select(g => (g.Key, g.Count(), g.Sum(x => x.Value))), "FixedKeys"),
            (MaybeKeyTotal total) => ValueTuple.Create(total.Key),
            expected);
    }

    [Theory]
    [InlineData(4)]
    public async Task ANullableShortTextKeySpillsAndEndsExact(int degree)
    {
        Dictionary<ValueTuple<string?>, MaybeTextTotal> expected = await SharedAsync("maybe texts", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => r.MaybeText).ToDictionary(g => ValueTuple.Create(g.Key), g => new MaybeTextTotal(g.Key, g.Count(), g.Sum(r => r.Value)));
        });
        await ExactAsync(
            degree,
            10,
            "maybe texts",
            file => Indexed(file.Scan<Row>().GroupBy(r => r.MaybeText).Select(g => (g.Key, g.Count(), g.Sum(x => x.Value))), "ShortTextKeys"),
            (MaybeTextTotal total) => ValueTuple.Create(total.Text),
            expected);
    }

    /// <summary>Texts of 27 bytes, past a short text's word: the index holds them as bytes, which write the null's place as theirs.</summary>
    [Theory]
    [InlineData(4)]
    public async Task ANullableLongTextKeySpillsAndEndsExact(int degree)
    {
        Dictionary<ValueTuple<string?>, MaybeTextTotal> expected = await SharedAsync("maybe names", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => r.MaybeName).ToDictionary(g => ValueTuple.Create(g.Key), g => new MaybeTextTotal(g.Key, g.Count(), g.Sum(r => r.Value)));
        });
        await ExactAsync(
            degree,
            10,
            "maybe names",
            file => Indexed(file.Scan<Row>().GroupBy(r => r.MaybeName).Select(g => (g.Key, g.Count(), g.Sum(x => x.Value))), "ShortTextKeys"),
            (MaybeTextTotal total) => ValueTuple.Create(total.Text),
            expected);
    }

    /// <summary>Two integers in one word, one of them null now and then, its null a bit of the word.</summary>
    [Theory]
    [InlineData(4)]
    public async Task ANullableIntegerAndAnIntegerSpillAsAWordAndEndExact(int degree)
    {
        Dictionary<(int?, int), MaybeKeySmall> expected = await SharedAsync("maybe keys and smalls", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => (r.MaybeKey, r.Small)).ToDictionary(g => g.Key, g => new MaybeKeySmall(g.Key.MaybeKey, g.Key.Small, g.Count()));
        });
        await ExactAsync(
            degree,
            10,
            "maybe keys and smalls",
            file => Indexed(file.Scan<Row>().GroupBy(r => (r.MaybeKey, r.Small)).Select(g => (g.Key.MaybeKey, g.Key.Small, g.Count())), "RawKeys"),
            (MaybeKeySmall count) => (count.Key, count.Small),
            expected);
    }

    /// <summary>A text and an integer, both null now and then: their numbers packed into a word of 64 bits.</summary>
    [Theory]
    [InlineData(4)]
    public async Task ANullableTextAndANullableIntegerSpillAsPartsAndEndExact(int degree)
    {
        Dictionary<(string?, int?), TextKeyCount> expected = await SharedAsync("maybe texts and keys", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => (r.MaybeText, r.MaybeKey)).ToDictionary(g => g.Key, g => new TextKeyCount(g.Key.MaybeText, g.Key.MaybeKey, g.Count()));
        });
        await ExactAsync(
            degree,
            10,
            "maybe texts and keys",
            file => Indexed(file.Scan<Row>().GroupBy(r => (r.MaybeText, r.MaybeKey)).Select(g => (g.Key.MaybeText, g.Key.MaybeKey, g.Count())), "PackedKeys"),
            (TextKeyCount count) => (count.Text, count.Key),
            expected);
    }

    /// <summary>Three columns null now and then: their numbers packed into a word of 128 bits.</summary>
    [Theory]
    [InlineData(4)]
    public async Task ThreeNullableColumnsSpillAsPartsAndEndExact(int degree)
    {
        Dictionary<(string?, int?, int?), TextKeySmallCount> expected = await SharedAsync("maybe texts, keys and smalls", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => (r.MaybeText, r.MaybeKey, r.MaybeSmall))
                .ToDictionary(g => g.Key, g => new TextKeySmallCount(g.Key.MaybeText, g.Key.MaybeKey, g.Key.MaybeSmall, g.Count()));
        });
        await ExactAsync(
            degree,
            10,
            "maybe texts, keys and smalls",
            file => Indexed(file.Scan<Row>().GroupBy(r => (r.MaybeText, r.MaybeKey, r.MaybeSmall)).Select(g => (g.Key.MaybeText, g.Key.MaybeKey, g.Key.MaybeSmall, g.Count())), "PackedKeys"),
            (TextKeySmallCount count) => (count.Text, count.Key, count.Small),
            expected);
    }

    /// <summary>Six columns, three of them null now and then, as the tuple of their values and as their parts' numbers.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SixColumnsWithNullsSpillAndEndExact(bool tuples)
    {
        Dictionary<(string, int?, int, string?, int, int?), SixMaybeCount> expected = await SharedAsync("six columns with nulls", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => (r.Name, r.MaybeKey, r.Small, r.MaybeText, r.Wide, r.MaybeSmall))
                .ToDictionary(g => g.Key, g => new SixMaybeCount(g.Key.Name, g.Key.MaybeKey, g.Key.Small, g.Key.MaybeText, g.Key.Wide, g.Key.MaybeSmall, g.Count()));
        });
        await ExactAsync(
            4,
            10,
            $"six columns with nulls, {(tuples ? "tuples" : "parts")}",
            file =>
            {
                Vorticity.Aggregation grouped = file.Scan<Row>().GroupBy(r => (r.Name, r.MaybeKey, r.Small, r.MaybeText, r.Wide, r.MaybeSmall))
                    .Select(g => (g.Key.Name, g.Key.MaybeKey, g.Key.Small, g.Key.MaybeText, g.Key.Wide, g.Key.MaybeSmall, g.Count()));
                grouped.Plan.Tuples = tuples;
                return Indexed(grouped, tuples ? "TupleKeys" : "PackedKeys");
            },
            (SixMaybeCount count) => (count.Name, count.Key, count.Small, count.Text, count.Wide, count.MaybeSmall),
            expected);
    }

    /// <summary>Nine columns, three of them null now and then, past what a word packs: each tuple's values encoded into bytes.</summary>
    [Fact]
    public async Task NineColumnsWithNullsSpillAsBytesAndEndExact()
    {
        Dictionary<(string, int, int, long, string, int, int?, string?, int?), NineMaybeCount> expected = await SharedAsync("nine columns with nulls", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => (r.Name, r.Key, r.Small, r.Value, r.Text, r.Wide, r.MaybeKey, r.MaybeText, r.MaybeSmall))
                .ToDictionary(
                    g => g.Key,
                    g => new NineMaybeCount(g.Key.Name, g.Key.Key, g.Key.Small, g.Key.Value, g.Key.Text, g.Key.Wide, g.Key.MaybeKey, g.Key.MaybeText, g.Key.MaybeSmall, g.Count()));
        });
        await ExactAsync(
            4,
            10,
            "nine columns with nulls",
            file => Indexed(
                file.Scan<Row>().GroupBy(r => (r.Name, r.Key, r.Small, r.Value, r.Text, r.Wide, r.MaybeKey, r.MaybeText, r.MaybeSmall))
                    .Select(g => (g.Key.Name, g.Key.Key, g.Key.Small, g.Key.Value, g.Key.Text, g.Key.Wide, g.Key.MaybeKey, g.Key.MaybeText, g.Key.MaybeSmall, g.Count())),
                "CompositeKeys"),
            (NineMaybeCount count) => (count.Name, count.Key, count.Small, count.Value, count.Text, count.Wide, count.MaybeKey, count.MaybeText, count.MaybeSmall),
            expected);
    }

    /// <summary><paramref name="grouped"/>, once its plan is shown to hold its groups in an index whose type's name starts with <paramref name="index"/>.</summary>
    private static Vorticity.Aggregation Indexed(Vorticity.Aggregation grouped, string index)
    {
        Assert.StartsWith(index, grouped.Plan.CreateKeys(sorted: false).GetType().Name, StringComparison.Ordinal);
        return grouped;
    }

    [Theory]
    [MemberData(nameof(Budgets))]
    public async Task ATextsExtremesByAnIntegerSpillAndEndExact(int degree, int percent)
    {
        Dictionary<int, KeyTexts> expected = await SharedAsync("texts' extremes by key", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => r.Key).ToDictionary(
                g => g.Key,
                g => new KeyTexts(g.Key, g.Select(r => r.Text).Min(StringComparer.Ordinal), g.Select(r => r.Text).Max(StringComparer.Ordinal)));
        });
        await ExactAsync(
            degree,
            percent,
            "texts' extremes by key",
            file => file.Scan<Row>().GroupBy(r => r.Key).Select(g => (g.Key, g.Min(x => x.Text), g.Max(x => x.Text))),
            (KeyTexts texts) => texts.Key,
            expected);
    }

    [Theory]
    [MemberData(nameof(Budgets))]
    public async Task ADistinctCountByAnIntegerSpillsAndEndsExact(int degree, int percent)
    {
        Dictionary<int, KeyCount> expected = await SharedAsync("distinct values by key", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => new KeyCount(g.Key, g.Select(r => r.Value).Distinct().LongCount()));
        });
        await ExactAsync(
            degree,
            percent,
            "distinct values by key",
            file => file.Scan<Row>().GroupBy(r => r.Key).Select(g => (g.Key, g.CountDistinct(x => x.Value))),
            (KeyCount count) => count.Key,
            expected);
    }

    // An approximate distinct count by a key of a few values each, its groups' hashes held in line: spilled, they are
    // written as the exact sketches they make, with no sketch made for them, and the answers are those of no spill, the
    // budget given back, no file left, and the peak within the ceiling: the doubling of a lane's arrays of first hashes
    // is asked whole before it comes.
    [Theory]
    [InlineData(1, 10)]
    [InlineData(4, 10)]
    [InlineData(14, 50)]
    public async Task AnApproximateDistinctCountByAnIntegerSpillsAndEndsAsItWould(int degree, int percent)
    {
        (string path, _) = await Fixture.Async;
        static async Task<Dictionary<int, KeyCount>> AnswersAsync(VortexSession session, string path)
        {
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Dictionary<int, KeyCount> answers = [];
            await foreach (KeyCount count in file.Scan<Row>().GroupBy(r => r.Key).Select(g => (g.Key, g.ApproximateCountDistinct(x => x.Value)))
                .As<KeyCount>().ToRecordsAsync(Ct))
            {
                answers.Add(count.Key, count);
            }

            return answers;
        }

        Dictionary<int, KeyCount> expected = await SharedAsync("approximate distinct values by key, unspilled", async () =>
        {
            await using VortexSession whole = VortexSession.Create(options => options.MemoryBudget = new QueryMemoryBudget(1L << 30));
            return await AnswersAsync(whole, path);
        });

        long peak = await SharedAsync(
            "peak of approximate distinct values by key",
            () => PeakAsync<KeyCount>(path, file => file.Scan<Row>().GroupBy(r => r.Key).Select(g => (g.Key, g.ApproximateCountDistinct(x => x.Value)))));
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(peak / 100 * percent);
            await using VortexSession session = Session(degree, budget, scratch);
            Assert.Equal(expected, await AnswersAsync(session, path));
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            Assert.True(budget.PeakBytes <= budget.CeilingBytes * 106 / 100, $"peak {budget.PeakBytes:N0} of {budget.CeilingBytes:N0}");
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(14, 10)]
    public async Task ADistinctCountByAWideIntegerHoldsItsPeakFromTheFirstBatch(int degree, int percent)
    {
        // A key of 10⁶ values numbered by value: a lane's first batch meets nearly every page of its span,
        // 4 MB a lane, past what the budget leaves each. Lanes that asked for their arrays' doubling until
        // they first turned held twice their budget before the first wrote its table.
        Dictionary<int, KeyCount> expected = await SharedAsync("distinct values by wide", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => r.Wide).ToDictionary(g => g.Key, g => new KeyCount(g.Key, g.Select(r => r.Value).Distinct().LongCount()));
        });
        await ExactAsync(
            degree,
            percent,
            "distinct values by wide",
            file => file.Scan<Row>().GroupBy(r => r.Wide).Select(g => (g.Key, g.CountDistinct(x => x.Value))),
            (KeyCount count) => count.Key,
            expected);
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(4, 10)]
    public async Task ATextsDistinctCountByAnIntegerSpillsAndEndsExact(int degree, int percent)
    {
        Dictionary<int, KeyCount> expected = await SharedAsync("distinct texts by key", async () =>
        {
            (_, Row[] rows) = await Fixture.Async;
            return rows.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => new KeyCount(g.Key, g.Select(r => r.Text).Distinct().LongCount()));
        });
        await ExactAsync(
            degree,
            percent,
            "distinct texts by key",
            file => file.Scan<Row>().GroupBy(r => r.Key).Select(g => (g.Key, g.CountDistinct(x => x.Text))),
            (KeyCount count) => count.Key,
            expected);
    }

    /// <summary>
    /// A budget that writes many small runs and merges them in many parts: the runs are gathered as they come and before they
    /// are merged, each byte read three times at the most, a page of the budget at a time rather than the stretch a part of
    /// every run takes, many times smaller.
    /// </summary>
    [Fact]
    public async Task ManySmallRunsAreGatheredBeforeTheyAreMerged()
    {
        (string path, Row[] rows) = await Fixture.Async;
        Dictionary<string, TextTotal> expected = rows.GroupBy(r => r.Text).ToDictionary(g => g.Key, g => new TextTotal(g.Key, g.Count(), g.Sum(r => r.Value)));
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(1L << 20);
            await using VortexSession session = Session(1, budget, scratch);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation grouped = file.Scan<Row>().GroupBy(r => r.Text).Select(g => (g.Key, g.Count(), g.Sum(x => x.Value)));
            Dictionary<string, TextTotal> read = [];
            await foreach (TextTotal total in grouped.As<TextTotal>().ToRecordsAsync(Ct))
            {
                read.Add(total.Text, total);
            }

            Assert.Equal(expected, read);
            AggregationRun run = grouped.Plan.LastRun!;
            long page = budget.CeilingBytes / 64;
            long stretch = run.SpilledBytes / Math.Max(1, (long)run.SpilledRuns * run.MergeParts);
            Assert.True(run.SpilledRuns > 8 && run.MergeParts > 8, $"{run.SpilledRuns} runs in {run.MergeParts} parts");
            Assert.True(8 * stretch < page, $"{run.SpilledBytes} bytes in {run.SpilledRuns} runs and {run.MergeParts} parts");
            Assert.True(10 * run.SpillReads * page <= 11 * run.SpillReadBytes, $"{run.SpillReads} reads of {run.SpillReadBytes} bytes, {page} a page");
            Assert.InRange(run.SpillReadBytes, 2 * run.SpilledBytes, 3 * run.SpilledBytes);
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    /// <summary>
    /// The arrays of a table written to the scratch, and of a part refused memory as it is read back, go back to the pool: a
    /// question whose groups spill, beside another that holds memory, makes few of them again once one like it ran. Left to the
    /// collector, they were made anew for each run.
    /// </summary>
    [Fact]
    public async Task TheTablesASpillLetsGoServeTheNext()
    {
        (string path, Row[] rows) = await Fixture.Async;
        int groups = rows.Select(r => r.Text).Distinct().Count();
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(2L << 20);
            await using VortexSession session = Session(1, budget, scratch);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            using QueryMemory another = new QueryMemory(budget);
            long least = long.MaxValue;
            for (int round = 0; round < 4; round++)
            {
                long before = GC.GetTotalAllocatedBytes(precise: true);
                Vorticity.Aggregation grouped = file.Scan<Row>().GroupBy(r => r.Text).Select(g => (g.Key, g.Count(), g.Sum(x => x.Value)));
                long read = 0;
                await foreach (RecordBatch batch in grouped.As<TextTotal>().ToBatchesAsync(Ct))
                {
                    using (batch)
                    {
                        read += batch.RowCount;
                    }
                }

                Assert.Equal(groups, read);
                Assert.True(grouped.Plan.LastRun!.SpilledRuns > 8, $"{grouped.Plan.LastRun.SpilledRuns} runs");
                least = Math.Min(least, GC.GetTotalAllocatedBytes(precise: true) - before);
            }

            // 22 MB with the arrays given back, 63 with them left to the collector.
            Assert.True(least < 40L << 20, $"{least:N0} bytes allocated by a question like the one before it");
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task LanesThatEachMeetMostKeysRetireAndWriteNothing()
    {
        // The texts, 50 000 values over 1.2M rows, each lane of 14 meeting most of them. Under three, four
        // and six times what one lane holds at its peak, the lanes that cannot grow merge into one table
        // and retire, and nothing goes to the scratch; without that, they spill. Measured from 1.5 to 14
        // times on 2026-10-09: retiring wrote nothing from 2.5 up, 0 to 4 runs at 2 and 22 at 1.5, where
        // the shared table's doubling did not fit; without it, 25 to 67 runs at every one. A single budget
        // at 2.5 sat on that edge, and its unit, one lane's peak, moves with what a lane holds beside its
        // groups. At four, the shared table sat at its growth point as the last lanes merged and went to
        // the scratch five times, until it filled tighter rather than doubled (WideKeyTable.Squeeze).
        (string path, Row[] rows) = await Fixture.Async;
        Dictionary<string, TextTotal> expected = rows.GroupBy(r => r.Text).ToDictionary(g => g.Key, g => new TextTotal(g.Key, g.Count(), g.Sum(r => r.Value)));
        Func<VortexFile, Vorticity.Aggregation> query = file => file.Scan<Row>().GroupBy(r => r.Text).Select(g => (g.Key, g.Count(), g.Sum(x => x.Value)));
        long result = await PeakAsync<TextTotal>(path, query);
        foreach ((int tenths, bool retire) in ((int, bool)[])[(30, true), (40, true), (60, true), (40, false)])
        {
            string scratch = TestScratch.Create("vorticity-group-spill-");
            try
            {
                QueryMemoryBudget budget = new QueryMemoryBudget(result / 10 * tenths);
                await using VortexSession session = Session(14, budget, scratch);
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                Vorticity.Aggregation grouped = query(file);
                grouped.Plan.LanesRetire = retire;
                Dictionary<string, TextTotal> read = [];
                await foreach (TextTotal total in grouped.As<TextTotal>().ToRecordsAsync(Ct))
                {
                    read.Add(total.Text, total);
                }

                Assert.Equal(expected, read);
                int runs = grouped.Plan.LastRun!.SpilledRuns;
                Assert.True(retire ? runs == 0 : runs > 0, $"{runs} runs under {tenths} tenths of one lane's peak, retiring {retire}");
                Assert.Equal(0, budget.ReservedBytes);
                Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            }
            finally
            {
                Directory.Delete(scratch, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task TheLastLaneThatRunsReadsTheRangesLeft(int free)
    {
        // Fourteen lanes planned, of which the session has a few free, the others held by other work: under a budget no lane's
        // table fits in, the lanes that run retire but for one, which reads what is left of the queue. Counted among the
        // fourteen, all of them retired, and the answer lacked the rows of the ranges no lane took.
        (string path, Row[] rows) = await Fixture.Async;
        Dictionary<string, TextTotal> expected = rows.GroupBy(r => r.Text).ToDictionary(g => g.Key, g => new TextTotal(g.Key, g.Count(), g.Sum(r => r.Value)));
        Func<VortexFile, Vorticity.Aggregation> query = file => file.Scan<Row>().GroupBy(r => r.Text).Select(g => (g.Key, g.Count(), g.Sum(x => x.Value)));
        long result = await PeakAsync<TextTotal>(path, query);
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            foreach (int tenths in (int[])[5, 10, 20])
            {
                QueryMemoryBudget budget = new QueryMemoryBudget(result / 10 * tenths);
                await using VortexSession session = Session(14, budget, scratch);
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                List<long> held = [];
                while (session.Lanes.TryEnter(out long entered))
                {
                    held.Add(entered);
                }

                held.TakeLast(free).ToList().ForEach(session.Lanes.Exit);
                Vorticity.Aggregation grouped = query(file);
                Dictionary<string, TextTotal> read = [];
                await foreach (TextTotal total in grouped.As<TextTotal>().ToRecordsAsync(Ct))
                {
                    read.Add(total.Text, total);
                }

                held.SkipLast(free).ToList().ForEach(session.Lanes.Exit);
                Assert.Equal(rows.Length, read.Values.Sum(t => t.Count));
                Assert.Equal(expected, read);
                Assert.Equal(0, budget.ReservedBytes);
            }
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Theory]
    [InlineData(200)]
    [InlineData(50)]
    [InlineData(10)]
    public async Task ADistinctOnATextSpillsAndTellsEachValueOnce(int percent)
    {
        // The reader's thread holds the index, the core unable to take a text: under the budget, the values
        // met before its first run are told as they come, the others at the end, each once; a window
        // takes its stretch of them.
        (string path, Row[] rows) = await Fixture.Async;
        HashSet<string> expected = [.. rows.Select(r => r.Name)];
        QueryMemoryBudget large = new QueryMemoryBudget(1L << 30);
        await using (VortexSession measure = Session(4, large, ScratchDirectories.Of(null)))
        await using (VortexFile file = await measure.OpenAsync(path, cancellationToken: Ct))
        {
            Assert.Equal(expected.Count, (await file.Scan<Row>().Select(r => r.Name).Distinct().ToListAsync(Ct)).Count);
        }

        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(large.PeakBytes / 100 * percent);
            await using VortexSession session = Session(4, budget, scratch);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            List<string> read = await file.Scan<Row>().Select(r => r.Name).Distinct().ToListAsync(Ct);
            Assert.Equal(expected.Count, read.Count);
            Assert.True(expected.SetEquals(read));
            List<string> window = await file.Scan<Row>().Select(r => r.Name).Distinct().Skip(100_000).Take(150_000).ToListAsync(Ct);
            Assert.Equal(150_000, window.Count);
            Assert.Equal(150_000, window.Distinct().Count());
            Assert.True(window.All(expected.Contains));
            Assert.Equal(0, budget.ReservedBytes);
            Assert.True(budget.PeakBytes <= budget.CeilingBytes * 106 / 100, $"peak {budget.PeakBytes:N0} of {budget.CeilingBytes:N0}");
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    /// <summary>
    /// Fewer values than a run has sections, long enough to pass the budget: the sections no value falls in hold no byte of
    /// the run, and each value is told once.
    /// </summary>
    [Theory]
    [InlineData(100)]
    [InlineData(1_000)]
    public async Task ADistinctOfAFewLongTextsSpillsSectionsThatHoldNothing(int values)
    {
        Named[] rows = new Named[8_000];
        for (int row = 0; row < rows.Length; row++)
        {
            int value = (int)((row * 7_919L) % Math.Min(values, 1 + (row / 4)));
            rows[row] = new Named(value % 97 == 13 ? null : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{value}:").PadRight(2_000_000 / values, (char)('a' + (value % 26))));
        }

        string scratch = TestScratch.Create("vorticity-group-spill-");
        string path = Path.Combine(scratch, "..", $"few-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        try
        {
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Named>(path))
            {
                await writer.WriteAsync<Named>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            QueryMemoryBudget budget = new QueryMemoryBudget(3L << 20);
            await using VortexSession session = Session(1, budget, scratch);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Aggregation<string?> names = file.Scan<Named>().With(new ScanOptions { BatchRows = 1_024 }).Select(r => r.Name).Distinct();
            AggregationPartition[] watched = [];
            ((DistinctQuery)names.Query).Plan.Watch = partitions => watched = partitions;
            List<string?> read = await names.ToListAsync(Ct);
            HashSet<string?> expected = [.. rows.Select(r => r.Name)];
            Assert.Equal(expected.Count, read.Count);
            Assert.True(expected.SetEquals(read));
            Assert.True(Assert.Single(watched).Evicted, $"nothing spilled under {budget.CeilingBytes:N0} bytes of a peak of {budget.PeakBytes:N0}");
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    [VortexRecord]
    public partial record struct Named(string? Name);

    /// <summary>The catalogue's aggregates by a text key, each in a query of its own.</summary>
    public static TheoryData<string> Catalogue => new TheoryData<string>
    {
        "count", "sum", "float sum", "average", "least", "greatest", "least text", "greatest text", "variance", "deviation",
        "distinct", "distinct text", "any", "all", "first", "last", "min by", "max by", "custom", "filtered", "filtered by a chosen row",
    };

    [Theory]
    [MemberData(nameof(Catalogue))]
    public async Task EveryAggregateOfTheCatalogueSpillsAndEndsAsItWould(string aggregate)
    {
        // Each answer as text, the same whether the lanes spill or not: every state the catalogue makes
        // goes to the scratch and comes back.
        (string path, _) = await Fixture.Async;
        Dictionary<string, string> expected = await AnswersAsync(path, aggregate, 1, new QueryMemoryBudget(1L << 30), ScratchDirectories.Of(null));
        long result = await CountPeakAsync(path);
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(result / 10);
            Assert.Equal(expected, await AnswersAsync(path, aggregate, 4, budget, scratch));
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task AStateWithReferencesIsRefusedTypedPastTheProcess()
    {
        // A caller's aggregator whose state holds a reference: no byte holds it, and the lanes cannot
        // spill it; past what the process holds, the typed refusal, nothing left.
        (string path, _) = await Fixture.Async;
        long result = await CountPeakAsync(path);
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(result / 10) { BoundsAsProcess = true };
            await using VortexSession session = Session(4, budget, scratch);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            await Assert.ThrowsAsync<VortexMemoryException>(async () =>
            {
                await foreach (NameLargest _ in file.Scan<Row>().GroupBy(r => r.Name).Select(g => (g.Key, g.Aggregate<double, LargestAsText, Largest>(x => x.Price)))
                    .As<NameLargest>().ToRecordsAsync(Ct))
                {
                }
            });
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    /// <summary>The peak of the count by the names at one lane, which sets the catalogue's budgets, measured once for the class.</summary>
    private static Task<long> CountPeakAsync(string path) =>
        SharedAsync("peak of the count by name", () => PeakAsync<NameAnswer>(path, file => Of(file, "count")));

    /// <summary>The query of one aggregate of the catalogue by the names, its answer as the second column.</summary>
    private static Vorticity.Aggregation Of(VortexFile file, string aggregate)
    {
        GroupedScan<Row, Sym<string>> names = file.Scan<Row>().GroupBy(r => r.Name);
        return aggregate switch
        {
            "count" => names.Select(g => (g.Key, g.Count())),
            "sum" => names.Select(g => (g.Key, g.Sum(x => x.Value))),
            "float sum" => names.Select(g => (g.Key, g.Sum(x => x.Price))),
            "average" => names.Select(g => (g.Key, g.Average(x => x.Value))),
            "least" => names.Select(g => (g.Key, g.Min(x => x.Value))),
            "greatest" => names.Select(g => (g.Key, g.Max(x => x.Price))),
            "least text" => names.Select(g => (g.Key, g.Min(x => x.Text))),
            "greatest text" => names.Select(g => (g.Key, g.Max(x => x.Text))),
            "variance" => names.Select(g => (g.Key, g.Variance(x => x.Value))),
            "deviation" => names.Select(g => (g.Key, g.StandardDeviation(x => x.Price))),
            "distinct" => names.Select(g => (g.Key, g.CountDistinct(x => x.Key))),
            "distinct text" => names.Select(g => (g.Key, g.CountDistinct(x => x.Text))),
            "any" => names.Select(g => (g.Key, g.Any(x => x.Value > 990))),
            "all" => names.Select(g => (g.Key, g.All(x => x.Small < 6))),
            "first" => names.Select(g => (g.Key, g.First().Value)),
            "last" => names.Select(g => (g.Key, g.Last().Text)),
            "min by" => names.Select(g => (g.Key, g.MinBy(x => x.Value).Text)),
            "max by" => names.Select(g => (g.Key, g.MaxBy(x => x.Price).Key)),
            "custom" => names.Select(g => (g.Key, g.Aggregate<long, UnitsTotal, long>(x => x.Value))),
            "filtered" => names.Where(g => g.Count() > 4).Select(g => (g.Key, g.Sum(x => x.Value))),
            "filtered by a chosen row" => names.Where(g => g.Last().Small > 2).Select(g => (g.Key, g.Count())),
            _ => throw new ArgumentOutOfRangeException(nameof(aggregate)),
        };
    }

    /// <summary>Each group's answer as text, a float's as its bits, read as the record the aggregate's answer takes.</summary>
    private static async Task<Dictionary<string, string>> AnswersAsync(string path, string aggregate, int degree, QueryMemoryBudget budget, string scratch)
    {
        await using VortexSession session = Session(degree, budget, scratch);
        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        Vorticity.Aggregation grouped = Of(file, aggregate);
        Dictionary<string, string> answers = [];
        switch (aggregate)
        {
            case "float sum":
                await foreach (NameDouble answer in grouped.As<NameDouble>().ToRecordsAsync(Ct))
                {
                    answers.Add(answer.Name, $"{BitConverter.DoubleToInt64Bits(answer.Value):X}");
                }

                break;
            case "average" or "greatest" or "variance" or "deviation":
                await foreach (NameMaybeDouble answer in grouped.As<NameMaybeDouble>().ToRecordsAsync(Ct))
                {
                    answers.Add(answer.Name, answer.Value is double value ? $"{BitConverter.DoubleToInt64Bits(value):X}" : "null");
                }

                break;
            case "least":
                await foreach (NameMaybeLong answer in grouped.As<NameMaybeLong>().ToRecordsAsync(Ct))
                {
                    answers.Add(answer.Name, $"{answer.Value}");
                }

                break;
            case "max by":
                await foreach (NameMaybeInt answer in grouped.As<NameMaybeInt>().ToRecordsAsync(Ct))
                {
                    answers.Add(answer.Name, $"{answer.Value}");
                }

                break;
            case "any" or "all":
                await foreach (NameBool answer in grouped.As<NameBool>().ToRecordsAsync(Ct))
                {
                    answers.Add(answer.Name, $"{answer.Value}");
                }

                break;
            case "least text" or "greatest text" or "last" or "min by":
                await foreach (NameText answer in grouped.As<NameText>().ToRecordsAsync(Ct))
                {
                    answers.Add(answer.Name, answer.Value ?? "null");
                }

                break;
            default:
                await foreach (NameAnswer answer in grouped.As<NameAnswer>().ToRecordsAsync(Ct))
                {
                    answers.Add(answer.Name, $"{answer.Value}");
                }

                break;
        }

        return answers;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(14)]
    public async Task AFloatSumBySpilledGroupsIsTheSameBitsAtEveryDegree(int degree)
    {
        // The indexed sum's states merge in any order: read back from runs in sections, a group's states
        // come together in another order than the lanes' merge, the same bits.
        (string path, _) = await Fixture.Async;
        Func<VortexFile, Vorticity.Aggregation> query = file => file.Scan<Row>().GroupBy(r => r.Name).Select(g => (g.Key, g.Sum(x => x.Price), g.Average(x => x.Price)));
        Dictionary<string, (long, long)> expected = await SharedAsync("price sums by name", () => BitsAsync(path, query, 1, new QueryMemoryBudget(1L << 30)));
        long result = await SharedAsync("peak of price sums by name", () => PeakAsync<NamePrice>(path, query));
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(result / 10);
            Assert.Equal(expected, await BitsAsync(path, query, degree, budget, scratch));
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }

        static async Task<Dictionary<string, (long, long)>> BitsAsync(string path, Func<VortexFile, Vorticity.Aggregation> query, int degree, QueryMemoryBudget budget, string? scratch = null)
        {
            await using VortexSession session = Session(degree, budget, scratch ?? ScratchDirectories.Of(null));
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation grouped = query(file);
            Dictionary<string, (long, long)> bits = [];
            await foreach (NamePrice price in grouped.As<NamePrice>().ToRecordsAsync(Ct))
            {
                bits.Add(price.Name, (BitConverter.DoubleToInt64Bits(price.Sum), BitConverter.DoubleToInt64Bits(price.Mean ?? double.NaN)));
            }

            Assert.True(scratch is null || grouped.Plan.LastRun!.SpilledRuns > 0, "no run written");
            return bits;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AnOrderAndAWindowOnSpilledGroupsHoldTheirAnswers(int degree)
    {
        // The spilled parts sorted in runs by the reader, then the window's first groups.
        (string path, _) = await Fixture.Async;
        NameTotal[] expected = [.. (await NameTotalsAsync()).Values
            .OrderByDescending(t => t.Total).ThenBy(t => t.Name, StringComparer.Ordinal).Take(1_000)];
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            long result = await NamesPeakAsync(path);
            QueryMemoryBudget budget = new QueryMemoryBudget(result / 10);
            await using VortexSession session = Session(degree, budget, scratch);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation ordered = file.Scan<Row>().GroupBy(r => r.Name)
                .OrderByDescending(g => g.Sum(x => x.Value)).ThenBy(g => g.Key).Take(1_000)
                .Select(g => (g.Key, g.Count(), g.Sum(x => x.Value)));
            List<NameTotal> read = [];
            await foreach (NameTotal total in ordered.As<NameTotal>().ToRecordsAsync(Ct))
            {
                read.Add(total);
            }

            Assert.Equal(expected, read);
            Assert.True(ordered.Plan.LastRun!.SpilledRuns > 0, "no run written");
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    /// <summary>
    /// A window past a filter and an order whose first column ties most groups: each part spilled gives the sort the groups
    /// the window reaches alone, and the answer is the one of every group sorted, ties broken by the key across the parts.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AWindowOnSpilledGroupsSortsTheGroupsItReachesAlone(int degree)
    {
        (string path, _) = await Fixture.Async;
        NameTotal[] kept = [.. (await NameTotalsAsync()).Values.Where(t => t.Count > 1)];
        NameTotal[] expected = [.. kept.OrderBy(t => t.Count).ThenBy(t => t.Name, StringComparer.Ordinal).Skip(25).Take(100)];
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            long result = await NamesPeakAsync(path);
            QueryMemoryBudget budget = new QueryMemoryBudget(result / 10);
            await using VortexSession session = Session(degree, budget, scratch);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation ordered = file.Scan<Row>().GroupBy(r => r.Name)
                .Where(g => g.Count() > 1).OrderBy(g => g.Count()).Skip(25).Take(100)
                .Select(g => (g.Key, g.Count(), g.Sum(x => x.Value)));
            List<NameTotal> read = [];
            await foreach (NameTotal total in ordered.As<NameTotal>().ToRecordsAsync(Ct))
            {
                read.Add(total);
            }

            Assert.Equal(expected, read);
            Assert.True(ordered.Plan.LastRun!.SpilledRuns > 0, "no run written");
            Assert.InRange(ordered.Plan.LastSortedGroups, 125, kept.Length / 4);
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(14)]
    public async Task AConsumerThatStopsAtItsFirstGroupGivesEverythingBack(int degree)
    {
        (string path, _) = await Fixture.Async;
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            long result = await NamesPeakAsync(path);
            QueryMemoryBudget budget = new QueryMemoryBudget(result / 10);
            await using VortexSession session = Session(degree, budget, scratch);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation grouped = Names(file);
            await foreach (NameTotal _ in grouped.As<NameTotal>().ToRecordsAsync(Ct))
            {
                break;
            }

            Assert.True(grouped.Plan.LastRun!.SpilledRuns > 0, "no run written");
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task ACancelledSpillLeavesNoFileAndNoReservation()
    {
        (string path, _) = await Fixture.Async;
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            long result = await NamesPeakAsync(path);
            QueryMemoryBudget budget = new QueryMemoryBudget(result / 10);
            await using VortexSession session = Session(4, budget, scratch);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            for (int after = 1; after <= 256; after *= 4)
            {
                using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                cancel.CancelAfter(TimeSpan.FromMilliseconds(after));

                // Done before the deadline, or called off by it: either ends with nothing reserved.
                await Refusals.ReadOrRefusedAsync<OperationCanceledException>(async () =>
                {
                    await foreach (NameTotal _ in Names(file).As<NameTotal>().ToRecordsAsync(cancel.Token))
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
        }
    }

    [Fact]
    public async Task TwoQueriesSpillAtOnceAndBothEndExact()
    {
        (string path, _) = await Fixture.Async;
        Dictionary<string, NameTotal> expected = await NameTotalsAsync();
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            long result = await NamesPeakAsync(path);
            QueryMemoryBudget first = new QueryMemoryBudget(result / 5);
            QueryMemoryBudget second = new QueryMemoryBudget(result / 5);
            await Task.WhenAll(ReadAsync(first), ReadAsync(second));
            Assert.Equal(0, first.ReservedBytes);
            Assert.Equal(0, second.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));

            async Task ReadAsync(QueryMemoryBudget budget)
            {
                await using VortexSession session = Session(4, budget, scratch);
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                Vorticity.Aggregation grouped = Names(file);
                Dictionary<string, NameTotal> read = [];
                await foreach (NameTotal total in grouped.As<NameTotal>().ToRecordsAsync(Ct))
                {
                    read.Add(total.Name, total);
                }

                Assert.Equal(expected, read);
                Assert.True(grouped.Plan.LastRun!.SpilledRuns > 0, "no run written");
            }
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task AScratchThatCannotBeWrittenFailsTheQueryCleanly()
    {
        (string path, _) = await Fixture.Async;
        long result = await NamesPeakAsync(path);
        QueryMemoryBudget budget = new QueryMemoryBudget(result / 10);
        await using VortexSession session = Session(4, budget, Path.Combine(ScratchDirectories.Of(null), $"vorticity-absent-{Guid.NewGuid():N}", "scratch"));
        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        await Assert.ThrowsAnyAsync<IOException>(async () =>
        {
            await foreach (NameTotal _ in Names(file).As<NameTotal>().ToRecordsAsync(Ct))
            {
            }
        });
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task AScratchBudgetTheSpillPassesFailsTheQueryCleanly()
    {
        (string path, _) = await Fixture.Async;
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            long result = await NamesPeakAsync(path);
            QueryMemoryBudget budget = new QueryMemoryBudget(result / 10);
            ScratchBudget room = new ScratchBudget(64 * 1024);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 4;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
                options.ScratchBudget = room;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            VortexMemoryException refused = await Assert.ThrowsAsync<VortexMemoryException>(async () =>
            {
                await foreach (NameTotal _ in Names(file).As<NameTotal>().ToRecordsAsync(Ct))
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
        }
    }

    /// <summary>A count and a sum by the names, a text key.</summary>
    private static Vorticity.Aggregation Names(VortexFile file) => file.Scan<Row>().GroupBy(r => r.Name).Select(g => (g.Key, g.Count(), g.Sum(x => x.Value)));

    /// <summary>What <see cref="Names"/> answers, from the rows, worked out once for the class.</summary>
    private static Task<Dictionary<string, NameTotal>> NameTotalsAsync() => SharedAsync("names", async () =>
    {
        (_, Row[] rows) = await Fixture.Async;
        return rows.GroupBy(r => r.Name).ToDictionary(g => g.Key, g => new NameTotal(g.Key, g.Count(), g.Sum(r => r.Value)));
    });

    /// <summary>The peak of <see cref="Names"/> at one lane, measured once for the class.</summary>
    private static Task<long> NamesPeakAsync(string path) => SharedAsync("peak of names", () => PeakAsync<NameTotal>(path, Names));

    /// <summary>
    /// The query under a budget of <paramref name="percent"/> of its result, at <paramref name="degree"/>:
    /// every group's answer, written to the scratch under half and a tenth of it, nothing at one lane under
    /// twice it; the peak of the lanes' tables within 6 % of the ceiling, nothing reserved and no file left
    /// after. The run, for what the test checks more. <paramref name="name"/> names the query, whose peak
    /// the rows of a theory share.
    /// </summary>
    private static async Task<AggregationRun> ExactAsync<TResult, TKey>(
        int degree, int percent, string name, Func<VortexFile, Vorticity.Aggregation> query, Func<TResult, TKey> keyOf, Dictionary<TKey, TResult> expected)
        where TResult : IVortexRecord<TResult>
        where TKey : notnull
    {
        (string path, _) = await Fixture.Async;
        string scratch = TestScratch.Create("vorticity-group-spill-");
        try
        {
            long result = await SharedAsync($"peak of {name}", () => PeakAsync<TResult>(path, query));
            QueryMemoryBudget budget = new QueryMemoryBudget(result / 100 * percent);
            await using VortexSession session = Session(degree, budget, scratch);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation grouped = query(file);
            Dictionary<TKey, TResult> read = [];
            long overdrawn = QueryMemory.OverdrawnBytes;
            await foreach (TResult record in grouped.As<TResult>().ToRecordsAsync(Ct))
            {
                read.Add(keyOf(record), record);
            }

            // No step gave back what the query no longer held: the spill's parts were given back twice, and the budget
            // counted less than the query held until it ended. The class runs alone, so the process's count is its own.
            Assert.Equal(overdrawn, QueryMemory.OverdrawnBytes);
            Assert.Equal(expected.Count, read.Count);
            foreach ((TKey key, TResult answer) in expected)
            {
                Assert.Equal(answer, read[key]);
            }

            // The lanes' runs, or the core's parts when the governor turned to it.
            AggregationRun run = grouped.Plan.LastRun!;
            int runs = run.SpilledRuns + (run.Core?.SpilledParts ?? 0);
            if (percent <= 50)
            {
                Assert.True(runs > 0, $"no run written under {budget.CeilingBytes:N0} bytes of {result:N0}");
            }
            else if (degree == 1)
            {
                Assert.Equal(0, runs);
            }

            // The lanes' tables keep within their budget; the core, under pressure, takes past it what a
            // stack asks more, and gives everything back (CorePressureTests).
            if (run.Core is null)
            {
                Assert.True(budget.PeakBytes <= budget.CeilingBytes * 106 / 100, $"peak {budget.PeakBytes:N0} of {budget.CeilingBytes:N0}");
            }

            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            return run;
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static VortexSession Session(int degree, QueryMemoryBudget budget, string scratch) => VortexSession.Create(options =>
    {
        options.MaxDegreeOfParallelism = degree;
        options.MemoryBudget = budget;
        options.ScratchDirectory = scratch;
    });

    /// <summary>What the query holds at most at one lane, under a budget that grants it all: its result, as a lane holds it.</summary>
    private static async Task<long> PeakAsync<TResult>(string path, Func<VortexFile, Vorticity.Aggregation> query)
        where TResult : IVortexRecord<TResult>
    {
        QueryMemoryBudget large = new QueryMemoryBudget(1L << 30);
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = 1;
            options.MemoryBudget = large;
        });

        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        await foreach (TResult _ in query(file).As<TResult>().ToRecordsAsync(Ct))
        {
        }

        return large.PeakBytes;
    }

    /// <summary>
    /// What the rows of a theory share, worked out once for the class under <paramref name="name"/>: an
    /// answer from the rows, or a query's peak at one lane, neither of which depends on the budget or the
    /// degree a row runs at.
    /// </summary>
    private static async Task<T> SharedAsync<T>(string name, Func<Task<T>> make)
        where T : notnull =>
        (T)await s_shared.GetOrAdd(name, _ => new Lazy<Task<object>>(async () => await make())).Value;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Lets go of what the theories shared once the class has run: a gigabyte of rows and answers, which lived for the rest of
    /// the process, and which the tests that measure its heap counted.
    /// </summary>
    public sealed class Shared : IDisposable
    {
        public void Dispose() => s_shared.Clear();
    }

    /// <summary>
    /// The rows, written once for the class: 300 000 names of twelve bytes, 150 000 integer keys, a small
    /// integer, a value of a thousand, texts of seven bytes among 50 000, a price over forty binades,
    /// of both signs, NaN one row in 97, and integers over a span of 10⁶. Then four columns null now and
    /// then: an integer among 150 000, null one row in 5; a text of seven bytes among 40 000, one in 7; a
    /// text of 27 bytes among 60 000, past what a short text's word holds, one in 6; a small integer, one
    /// in 3.
    /// </summary>
    private static class Fixture
    {
        internal static Task<(string Path, Row[] Rows)> Async => SharedAsync("rows", WriteAsync);

        private static async Task<(string, Row[])> WriteAsync()
        {
            Row[] rows = new Row[GroupSpillTests.Rows];
            for (int row = 0; row < rows.Length; row++)
            {
                ulong mix = Mix((ulong)row);
                double price = row % 97 == 0 ? double.NaN : Math.ScaleB(((mix >> 11) % 1_000_003) + 1, (int)((mix >> 52) % 41) - 20) * ((mix & 1) == 0 ? 1 : -1);
                rows[row] = new Row(
                    $"name-{mix % 300_000:D7}",
                    (int)((mix >> 20) % 150_000),
                    (int)((mix >> 40) % 7),
                    (long)((mix >> 44) % 1_000),
                    $"t-{(mix >> 8) % 50_000:D5}",
                    price,
                    (int)((mix >> 24) % 1_000_000),
                    mix % 5 == 0 ? null : (int)((mix >> 28) % 150_000),
                    mix % 7 == 1 ? null : $"u-{(mix >> 16) % 40_000:D5}",
                    mix % 6 == 2 ? null : $"a-long-nullable-name-{(mix >> 4) % 60_000:D6}",
                    mix % 3 == 0 ? null : (int)((mix >> 36) % 5));
            }

            string directory = System.IO.Path.Combine(AppContext.BaseDirectory, "group-spill");
            Directory.CreateDirectory(directory);
            string path = System.IO.Path.Combine(directory, $"rows-{Environment.ProcessId}.vortex");
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path))
            {
                await writer.WriteAsync<Row>(rows, CancellationToken.None);
                await writer.CompleteAsync(CancellationToken.None);
            }

            return (path, rows);
        }
    }

    private static ulong Mix(ulong x)
    {
        x += 0x9E37_79B9_7F4A_7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D0_49BB_1331_11EBUL;
        return x ^ (x >> 31);
    }

    [VortexRecord]
    public partial record struct Row(
        string Name, int Key, int Small, long Value, string Text, double Price, int Wide, int? MaybeKey, string? MaybeText, string? MaybeName, int? MaybeSmall);

    [VortexRecord]
    public partial record struct NamePrice(string Name, double Sum, double? Mean);

    [VortexRecord]
    public partial record struct TextTotal(string Text, long Count, long Total);

    [VortexRecord]
    public partial record struct NameAnswer(string Name, long Value);

    [VortexRecord]
    public partial record struct NameDouble(string Name, double Value);

    [VortexRecord]
    public partial record struct NameMaybeDouble(string Name, double? Value);

    [VortexRecord]
    public partial record struct NameMaybeLong(string Name, long? Value);

    [VortexRecord]
    public partial record struct NameMaybeInt(string Name, int? Value);

    [VortexRecord]
    public partial record struct NameBool(string Name, bool Value);

    [VortexRecord]
    public partial record struct NameText(string Name, string? Value);

    [VortexRecord]
    public partial record struct NameLargest(string Name, Largest Value);

    [VortexRecord]
    public partial record struct NameTotal(string Name, long Count, long Total);

    [VortexRecord]
    public partial record struct PairTotal(string Name, int Small, long Count, long Total);

    [VortexRecord]
    public partial record struct SixCount(string Name, int Key, int Small, string Text, int Wide, long Value, long Count);

    [VortexRecord]
    public partial record struct KeyTexts(int Key, string? Least, string? Greatest);

    [VortexRecord]
    public partial record struct KeyCount(int Key, long Count);

    [VortexRecord]
    public partial record struct MaybeKeyTotal(int? Key, long Count, long Total);

    [VortexRecord]
    public partial record struct MaybeTextTotal(string? Text, long Count, long Total);

    [VortexRecord]
    public partial record struct MaybeKeySmall(int? Key, int Small, long Count);

    [VortexRecord]
    public partial record struct TextKeyCount(string? Text, int? Key, long Count);

    [VortexRecord]
    public partial record struct TextKeySmallCount(string? Text, int? Key, int? Small, long Count);

    [VortexRecord]
    public partial record struct SixMaybeCount(string Name, int? Key, int Small, string? Text, int Wide, int? MaybeSmall, long Count);

    [VortexRecord]
    public partial record struct NineMaybeCount(string Name, int Key, int Small, long Value, string Text, int Wide, int? MaybeKey, string? MaybeText, int? MaybeSmall, long Count);
}
