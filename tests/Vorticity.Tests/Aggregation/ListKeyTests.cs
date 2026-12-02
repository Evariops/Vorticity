// A list as a group's key: two lists are one key when they hold as many elements, equal one by one, a null element equal to a
// null alone; a null list is a group of its own, apart from the empty list. The keys order as their elements do, one by one,
// a list before the lists it starts.
//
// THE ORACLE IS LINQ OVER THE ROWS WRITTEN: each row's list spelled out as a string that tells a null list, an empty one and a
// null element apart, and grouped by it.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Dataset;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class ListKeyTests
{
    private const int Rows = 30_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Each distinct stack is a group, its rows and its sum the oracle's, on one lane and on up to fourteen; with the core
    /// asked for, which a list key does not travel to (it is not carried in batches), the lanes' tables hold the groups.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(8, false)]
    [InlineData(14, false)]
    [InlineData(8, true)]
    [InlineData(14, true)]
    public async Task ListsGroupByTheirElements(int degree, bool core)
    {
        Sample[] rows = Samples(7);
        await WithFileAsync(rows, degree, async file =>
        {
            Dictionary<string, (long Rows, long Total)> expected = rows.GroupBy(r => Name(r.Stack))
                .ToDictionary(g => g.Key, g => ((long)g.Count(), g.Sum(r => r.Value)), StringComparer.Ordinal);
            Vorticity.Aggregation grouped = file.Scan<Sample>().GroupBy(r => r.Stack).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value)));
            grouped.Plan.Core = core;
            List<StackTotal> totals = await grouped.As<StackTotal>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Assert.Null(grouped.Plan.LastRun!.Core);
            Assert.True(expected.Count > 500, $"{expected.Count} stacks");
            Assert.Equal(expected.Count, totals.Count);
            foreach (StackTotal total in totals)
            {
                Assert.Equal(expected[Name(total.Stack)], (total.Rows, total.Total));
            }
        });
    }

    /// <summary>
    /// A null list, the empty list, a list with a null element, texts that hold a zero and lists that start others: each its
    /// own group.
    /// </summary>
    [Fact]
    public async Task ANullListIsAGroupApartFromTheEmptyOne()
    {
        Tagged[] rows = Tags(11);
        await WithFileAsync(rows, 4, async file =>
        {
            Dictionary<string, long> expected = rows.GroupBy(r => Name(r.Tags)).ToDictionary(g => g.Key, g => (long)g.Count(), StringComparer.Ordinal);
            List<TagCount> counts = await file.Scan<Tagged>().GroupBy(r => r.Tags)
                .Select(g => (g.Key, g.Count()))
                .As<TagCount>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Assert.Contains(Name((string?[]?)null), expected.Keys);
            Assert.Contains(Name(Array.Empty<string?>()), expected.Keys);
            Assert.Contains(Name(["a", null]), expected.Keys);
            Assert.Contains(Name(["a\0b"]), expected.Keys);
            Assert.Equal(expected.Count, counts.Count);
            foreach (TagCount count in counts)
            {
                Assert.Equal(expected[Name(count.Tags)], count.Rows);
            }
        });
    }

    /// <summary>Lists of numbers, negatives and extremes among them, in the order of their elements one by one: the oracle's.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(14)]
    public async Task NumbersOrderAsTheirValues(int degree)
    {
        Walk[] rows = Walks(13);
        await WithFileAsync(rows, degree, async file =>
        {
            List<(string, long)> expected = [.. rows.GroupBy(r => Name(r.Path)).Select(g => (g.First().Path, (long)g.Count()))
                .OrderBy(g => g.Path, NumbersComparer.Instance).Select(g => (Name(g.Path), g.Item2))];
            List<WalkCount> counts = await file.Scan<Walk>().GroupBy(r => r.Path)
                .OrderBy(g => g.Key)
                .Select(g => (g.Key, g.Count()))
                .As<WalkCount>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Assert.Equal(expected, counts.Select(c => (Name(c.Path), c.Rows)));
        });
    }

    /// <summary>
    /// Lists of text in descending order: element by element, a value before a null element and a list before those it
    /// starts, all turned round, and the null list last whichever the direction.
    /// </summary>
    [Fact]
    public async Task TextListsOrderDescendingTheNullListLast()
    {
        Tagged[] rows = Tags(31);
        await WithFileAsync(rows, 4, async file =>
        {
            List<string> expected = [.. rows.Select(r => r.Tags).Where(t => t is not null).DistinctBy(Name)
                .OrderByDescending(t => t, TagsComparer.Instance).Select(Name).Append(Name((string?[]?)null))];
            List<TagCount> counts = await file.Scan<Tagged>().GroupBy(r => r.Tags)
                .OrderByDescending(g => g.Key)
                .Select(g => (g.Key, g.Count()))
                .As<TagCount>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Assert.Equal(expected, counts.Select(c => Name(c.Tags)));
        });
    }

    /// <summary>
    /// Two lists and a text in one key, which their numbers in indexes of their own make: the oracle's groups, on up to
    /// fourteen lanes, the core asked for and refused as a list alone refuses it.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(8, true)]
    [InlineData(14, false)]
    [InlineData(14, true)]
    public async Task TwoListsAndATextGroupTogether(int degree, bool core)
    {
        Sample[] rows = Samples(17);
        await WithFileAsync(rows, degree, async file =>
        {
            Dictionary<string, long> expected = rows.GroupBy(r => $"{Name(r.Stack)}|{Name(r.Files)}|{r.Service}")
                .ToDictionary(g => g.Key, g => g.Sum(r => r.Value), StringComparer.Ordinal);
            Vorticity.Aggregation grouped = file.Scan<Sample>().GroupBy(r => (r.Stack, r.Files, r.Service))
                .Select(g => (g.Key.Stack, g.Key.Files, g.Key.Service, g.Sum(r => r.Value)));
            grouped.Plan.Core = core;
            List<TripleTotal> totals = await grouped.As<TripleTotal>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Assert.Null(grouped.Plan.LastRun!.Core);
            Assert.Equal(expected.Count, totals.Count);
            foreach (TripleTotal total in totals)
            {
                Assert.Equal(expected[$"{Name(total.Stack)}|{Name(total.Files)}|{total.Service}"], total.Total);
            }
        });
    }

    /// <summary>A dataset's appends, then the object a compaction writes of them with its synopses: the oracle's groups both times.</summary>
    [Fact]
    public async Task ADatasetGroupsByAListBeforeAndAfterACompaction()
    {
        Sample[] rows = Samples(41);
        Dictionary<string, (long Rows, long Total)> expected = rows.GroupBy(r => $"{r.Service}|{Name(r.Stack)}")
            .ToDictionary(g => g.Key, g => ((long)g.Count(), g.Sum(r => r.Value)), StringComparer.Ordinal);
        await using MemoryObjectStore store = new MemoryObjectStore();
        DatasetOptions options = new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Sample.Service)),
                SortKey = [LayoutValue.Column(nameof(Sample.Value))],
                MergeFanout = 8,
                CalmAfter = null,
            },
            ContentsObjectBytes = 0,
        };
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Sample.Schema, options, Ct);

        // Eight appends, which a fan-out of eight merges into one object, its contents and synopses kept whatever its size.
        for (int o = 0; o < 8; o++)
        {
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Sample>(rows.AsSpan(o * (Rows / 8), Rows / 8).ToArray(), Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        Assert.Equal(expected, await TotalsAsync());
        Assert.NotNull(await dataset.CompactAsync(cancellationToken: Ct));
        Assert.Equal(expected, await TotalsAsync());

        async Task<Dictionary<string, (long Rows, long Total)>> TotalsAsync()
        {
            Dictionary<string, (long Rows, long Total)> totals = new(StringComparer.Ordinal);
            await foreach (ServiceStackTotal total in dataset.Scan<Sample>().GroupBy(r => (r.Service, r.Stack))
                .Select(g => (g.Key.Service, g.Key.Stack, g.Count(), g.Sum(r => r.Value))).As<ServiceStackTotal>().ToRecordsAsync(Ct))
            {
                totals.Add($"{total.Service}|{Name(total.Stack)}", (total.Rows, total.Total));
            }

            return totals;
        }
    }

    /// <summary>The partials of a question's parts, sent as bytes and merged, give the whole question's answer.</summary>
    [Fact]
    public async Task PartsMergeToTheWholeAnswer()
    {
        Sample[] rows = Samples(19);
        await WithFileAsync(rows, 4, async file =>
        {
            Dictionary<string, (long, long)> whole = await TotalsAsync(Totals(file.Scan<Sample>()));
            RowRange[] parts = await Totals(file.Scan<Sample>()).PartsAsync(3, Ct);
            Assert.InRange(parts.Length, 2, 3);
            List<AggregationPartial> partials = [];
            foreach (RowRange part in parts)
            {
                AggregationPartial partial = await Totals(file.Scan<Sample>().Rows(part)).PartialAsync(Ct);
                partials.Add(AggregationPartial.FromBytes(partial.Bytes.ToArray()));
            }

            partials.Reverse();
            Assert.Equal(whole, await TotalsAsync(Totals(file.Scan<Sample>()).Merge(partials)));
        });

        static Vorticity.Aggregation Totals(Scan<Sample> scan) => scan.GroupBy(r => r.Stack).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value)));

        static async Task<Dictionary<string, (long, long)>> TotalsAsync(Vorticity.Aggregation question)
        {
            Dictionary<string, (long, long)> totals = new(StringComparer.Ordinal);
            await foreach (StackTotal total in question.As<StackTotal>().ToRecordsAsync(Ct))
            {
                totals.Add(Name(total.Stack), (total.Rows, total.Total));
            }

            return totals;
        }
    }

    /// <summary>
    /// A key of lists whose tables pass the question's budget goes to the scratch and comes back exact, everything given back:
    /// the lanes' tables spill, since the governor cannot turn to a core the key does not travel to.
    /// </summary>
    [Theory]
    [InlineData(4)]
    [InlineData(14)]
    public async Task AListKeySpillsAndEndsExact(int degree)
    {
        Sample[] rows = Samples(23, distinct: true);
        await WithPathAsync(rows, async path =>
        {
            Dictionary<string, (long Rows, long Total)> expected = rows.GroupBy(r => Name(r.Stack))
                .ToDictionary(g => g.Key, g => ((long)g.Count(), g.Sum(r => r.Value)), StringComparer.Ordinal);
            QueryMemoryBudget large = new QueryMemoryBudget(1L << 30);
            await using (VortexSession measured = VortexSession.Create(o => { o.MaxDegreeOfParallelism = 1; o.MemoryBudget = large; }))
            {
                await using VortexFile file = await measured.OpenAsync(path, cancellationToken: Ct);
                await foreach (StackTotal _ in Totals(file).As<StackTotal>().ToRecordsAsync(Ct))
                {
                }
            }

            string scratch = TestScratch.Create("vorticity-list-keys-");
            try
            {
                QueryMemoryBudget budget = new QueryMemoryBudget(large.PeakBytes / 10);
                await using VortexSession session = VortexSession.Create(o =>
                {
                    o.MaxDegreeOfParallelism = degree;
                    o.MemoryBudget = budget;
                    o.ScratchDirectory = scratch;
                });
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                Vorticity.Aggregation grouped = Totals(file);
                Dictionary<string, (long Rows, long Total)> read = new(StringComparer.Ordinal);
                await foreach (StackTotal total in grouped.As<StackTotal>().ToRecordsAsync(Ct))
                {
                    read.Add(Name(total.Stack), (total.Rows, total.Total));
                }

                Assert.Equal(expected.Count, read.Count);
                foreach ((string stack, (long Rows, long Total) answer) in expected)
                {
                    Assert.Equal(answer, read[stack]);
                }

                AggregationRun run = grouped.Plan.LastRun!;
                Assert.Null(run.Core);
                Assert.True(run.SpilledRuns > 0, $"no run written under {budget.CeilingBytes:N0} bytes of {large.PeakBytes:N0}");
                Assert.Equal(0, budget.ReservedBytes);
                Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            }
            finally
            {
                Directory.Delete(scratch, recursive: true);
            }
        });

        static Vorticity.Aggregation Totals(VortexFile file) => file.Scan<Sample>().GroupBy(r => r.Stack).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value)));
    }

    /// <summary>A key of more than eight columns encodes each row's values into bytes, which hold no list: it says so.</summary>
    [Fact]
    public async Task AKeyOfMoreThanEightColumnsRefusesAList()
    {
        Sample[] rows = Samples(29);
        await WithFileAsync(rows, 1, async file =>
        {
            await Assert.ThrowsAsync<VortexUnsupportedException>(async () =>
                await file.Scan<Sample>()
                    .GroupBy(r => (r.Stack, r.Service, r.Value, r.Service, r.Value, r.Service, r.Value, r.Service, r.Value))
                    .Select(g => g.Count())
                    .ToListAsync(Ct));
        });
    }

    /// <summary>
    /// Stacks from a few roots down a vocabulary that branches less as it goes deeper, as a program's calls do: some empty,
    /// the rest one to twelve frames, each function in one of two files, in one of three services. With
    /// <paramref name="distinct"/>, most stacks come once, a key whose groups are nearly its rows.
    /// </summary>
    private static Sample[] Samples(int seed, bool distinct = false)
    {
        Random random = new Random(seed);
        Sample[] rows = new Sample[distinct ? 4 * Rows : Rows];
        for (int i = 0; i < rows.Length; i++)
        {
            int depth = random.Next(20) == 0 ? 0 : 1 + random.Next(12);
            string[] stack = new string[depth];
            string[] files = new string[depth];
            int node = random.Next(3);
            for (int d = 0; d < depth; d++)
            {
                node = (node * 7) + random.Next(Math.Max(1, 4 - (d / 3)));
                stack[depth - 1 - d] = distinct ? $"f{d}.{random.Next(1_000_000)}" : $"f{d}.{node % 97}";
                files[depth - 1 - d] = $"file{node % 2}.go";
            }

            rows[i] = new Sample(stack, files, $"service-{random.Next(3)}", 1 + random.Next(1_000));
        }

        return rows;
    }

    /// <summary>Tags: null lists, empty lists, null elements, a text that holds a zero, and lists that start one another.</summary>
    private static Tagged[] Tags(int seed)
    {
        string?[]?[] lists = [null, [], [null], ["a"], ["a", null], ["a", "b"], ["ab"], ["a\0b"], ["a\0"], ["a", "\0"], ["", "a"], [""], ["b", "a"]];
        Random random = new Random(seed);
        Tagged[] rows = new Tagged[Rows];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new Tagged(lists[random.Next(lists.Length)], random.Next(100));
        }

        return rows;
    }

    /// <summary>Paths of numbers, negatives and the extremes among them, zero to four long.</summary>
    private static Walk[] Walks(int seed)
    {
        long[] values = [long.MinValue, -1_000_000_000_000, -3, -1, 0, 1, 2, 255, 256, 65_536, long.MaxValue];
        Random random = new Random(seed);
        Walk[] rows = new Walk[Rows];
        for (int i = 0; i < rows.Length; i++)
        {
            long[] path = new long[random.Next(5)];
            for (int p = 0; p < path.Length; p++)
            {
                path[p] = values[random.Next(values.Length)];
            }

            rows[i] = new Walk(path, random.Next(100));
        }

        return rows;
    }

    /// <summary>A list spelled out so that a null list, the empty list and a null element differ.</summary>
    private static string Name(string?[]? list) =>
        list is null ? "null" : "[" + string.Join("\u0001", list.Select(e => e is null ? "\u0002" : "\u0003" + e)) + "]";

    private static string Name(ReadOnlyMemory<string> list) => Name(list.ToArray());

    private static string Name(ReadOnlyMemory<string?>? list) => Name(list?.ToArray());

    private static string Name(long[] path) => "[" + string.Join(",", path) + "]";

    private static string Name(ReadOnlyMemory<long> path) => Name(path.ToArray());

    /// <summary>Paths element by element, each by its value, a path before those it starts.</summary>
    private sealed class NumbersComparer : IComparer<long[]>
    {
        internal static readonly NumbersComparer Instance = new NumbersComparer();

        public int Compare(long[]? x, long[]? y)
        {
            for (int i = 0; i < Math.Min(x!.Length, y!.Length); i++)
            {
                int c = x[i].CompareTo(y[i]);
                if (c != 0)
                {
                    return c;
                }
            }

            return x.Length.CompareTo(y.Length);
        }
    }

    /// <summary>Lists of text element by element, each by its bytes, a value before a null element, a list before those it starts.</summary>
    private sealed class TagsComparer : IComparer<string?[]?>
    {
        internal static readonly TagsComparer Instance = new TagsComparer();

        public int Compare(string?[]? x, string?[]? y)
        {
            for (int i = 0; i < Math.Min(x!.Length, y!.Length); i++)
            {
                int c = (x[i], y[i]) switch
                {
                    (null, null) => 0,
                    (null, _) => 1,
                    (_, null) => -1,
                    (string left, string right) => string.CompareOrdinal(left, right),
                };
                if (c != 0)
                {
                    return c;
                }
            }

            return x.Length.CompareTo(y.Length);
        }
    }

    private static async Task WithFileAsync<TRow>(TRow[] rows, int degree, Func<VortexFile, Task> body)
        where TRow : IVortexRecord<TRow>
    {
        await WithPathAsync(rows, async path =>
        {
            await using VortexSession session = VortexSession.Create(o => o.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            await body(file);
        });
    }

    private static async Task WithPathAsync<TRow>(TRow[] rows, Func<string, Task> body)
        where TRow : IVortexRecord<TRow>
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "list-keys");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"rows-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        try
        {
            // Small chunks, so that the scan is cut into parts that several lanes fold.
            VortexWriteOptions options = new VortexWriteOptions { BlockRows = 1_024, ChunkTargetBytes = 32 << 10 };
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<TRow>(path, options))
            {
                await writer.WriteAsync<TRow>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            await body(path);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [VortexRecord]
    public partial record struct Sample(string[] Stack, string[] Files, string Service, long Value);

    [VortexRecord]
    public partial record struct Tagged(string?[]? Tags, long Value);

    [VortexRecord]
    public partial record struct Walk(long[] Path, long Value);

    [VortexRecord]
    public partial record struct StackTotal(ReadOnlyMemory<string> Stack, long Rows, long Total);

    [VortexRecord]
    public partial record struct TagCount(ReadOnlyMemory<string?>? Tags, long Rows);

    [VortexRecord]
    public partial record struct WalkCount(ReadOnlyMemory<long> Path, long Rows);

    [VortexRecord]
    public partial record struct ServiceStackTotal(string Service, ReadOnlyMemory<string> Stack, long Rows, long Total);

    [VortexRecord]
    public partial record struct TripleTotal(ReadOnlyMemory<string> Stack, ReadOnlyMemory<string> Files, string Service, long Total);
}
