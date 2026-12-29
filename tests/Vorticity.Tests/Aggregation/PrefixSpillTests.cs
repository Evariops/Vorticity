// A group by the prefixes of a list whose paths the budget does not hold: its tables go to the scratch, and come back merged.
// Every question gives what it gives in memory, holds its budget over ten times the rows, and fails for want of no memory.
//
// THE ORACLE IS THE SAME QUESTION UNDER A BUDGET THAT HOLDS EVERY PATH, which PrefixGroupTests holds to LINQ.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class PrefixSpillTests(PrefixSpillTests.Files files) : IClassFixture<PrefixSpillTests.Files>
{
    private const long Budget = 4L << 20;
    private const int Few = 20_000;
    private const int Many = 200_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, Func<VortexFile, Task<long>>> s_questions = new Dictionary<string, Func<VortexFile, Task<long>>>
    {
        ["every path"] = file => SumAsync(Frames(file.Scan<Call>().GroupByPrefixes(r => r.Stack, ListEnd.Last))),
        ["from the first"] = file => SumAsync(Frames(file.Scan<Call>().GroupByPrefixes(r => r.Stack, ListEnd.First))),
        ["of a floor"] = file => SumAsync(Frames(file.Scan<Call>().GroupByPrefixes(r => r.Stack, ListEnd.Last).Where(g => g.Sum(r => r.Value) >= 1_000))),
        ["the heaviest"] = file => InOrderAsync(Frames(file.Scan<Call>().GroupByPrefixes(r => r.Stack, ListEnd.Last).OrderByDescending(g => g.Sum(r => r.Value)).Take(100))),
        ["the lightest"] = file => InOrderAsync(Frames(file.Scan<Call>().GroupByPrefixes(r => r.Stack, ListEnd.Last).OrderBy(g => g.Sum(r => r.Value)).Skip(1_000).Take(9_000))),
        ["all in order"] = file => InOrderAsync(Frames(file.Scan<Call>().GroupByPrefixes(r => r.Stack, ListEnd.Last).OrderByDescending(g => g.Count()))),
        ["counted"] = async file =>
        {
            long groups = 0;
            await foreach (long rows in file.Scan<Call>().GroupByPrefixes(r => r.Stack, ListEnd.Last).Skip(500).Select(g => g.Count()).ToValuesAsync(Ct))
            {
                groups += Math.Min(rows, 1);
            }

            return groups;
        },
        ["of two lists"] = file => SumAsync(Pairs(file.Scan<Call>().GroupByPrefixes(r => (r.Stack, r.Lines), ListEnd.Last)
            .Select(g => (g.Key.Stack, g.Key.Lines, g.Sum(r => r.Value), g.Ending.Sum(r => r.Value))).As<Placed>().ToRecordsAsync(Ct))),
    };

    public static TheoryData<string, int, int> Cases
    {
        get
        {
            TheoryData<string, int, int> cases = [];
            foreach (string question in s_questions.Keys)
            {
                cases.Add(question, 1, 1);
                cases.Add(question, 4, 1);
                cases.Add(question, 4, 4);
                cases.Add(question, 8, 1);
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TenTimesTheRowsHoldNoMore(string question, int degree, int together)
    {
        (long few, _) = await PeakAsync(question, degree, together, files.FewPath);
        (long many, long unbounded) = await PeakAsync(question, degree, together, files.ManyPath);
        Assert.True(unbounded > 8 * Budget, $"{question}: {unbounded >> 10} KiB held with room for every path, too few to tell");
        long most = Budget + (512L << 10) + (degree * together * (128L << 10));
        Assert.True(
            few <= most && many <= most,
            $"{question} at {degree}, {together} together: {few >> 10} KiB held at its peak over {Few} rows, {many >> 10} over {Many}, under {Budget >> 10}");
    }

    /// <summary>Takes refused at random, within the budget and past it: every one answers, and leaves nothing behind.</summary>
    [Theory]
    [InlineData("every path", 1)]
    [InlineData("every path", 4)]
    [InlineData("the heaviest", 4)]
    [InlineData("all in order", 1)]
    [InlineData("of two lists", 4)]
    public async Task EveryQuestionAnswersWhateverItIsRefused(string question, int degree)
    {
        long expected = (await AskAsync(question, 4, 1, new QueryMemoryBudget(2L << 30), files.FewPath, scratch: null))[0];
        (int OneIn, bool Past, long Budget)[] draws = [(2, false, 1L << 30), (7, true, 1L << 30), (3, true, Budget), (50, false, Budget)];
        for (int seed = 0; seed < draws.Length; seed++)
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(draws[seed].Budget);
            string scratch = TestScratch.Create("vorticity-prefixes-");
            using (InjectedRefusals.Arm(draws[seed].OneIn, seed, draws[seed].Past))
            {
                Assert.Equal(expected, (await AskAsync(question, degree, 1, budget, files.FewPath, scratch))[0]);
            }

            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            Directory.Delete(scratch);
        }
    }

    private static async Task<(long Held, long Unbounded)> PeakAsync(string question, int degree, int together, string path)
    {
        QueryMemoryBudget large = new QueryMemoryBudget(2L << 30);
        long expected = (await AskAsync(question, 4, 1, large, path, scratch: null))[0];
        QueryMemoryBudget budget = new QueryMemoryBudget(Budget);
        Assert.All(await AskAsync(question, degree, together, budget, path, scratch: null), answer => Assert.Equal(expected, answer));
        Assert.Equal(0, budget.ReservedBytes);
        return (budget.PeakBytes, large.PeakBytes);
    }

    private static async Task<long[]> AskAsync(string question, int degree, int together, QueryMemoryBudget budget, string path, string? scratch)
    {
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MemoryBudget = budget;
            options.ScratchDirectory = scratch ?? options.ScratchDirectory;
        });
        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        return await Task.WhenAll(Enumerable.Range(0, together).Select(_ => Task.Run(() => s_questions[question](file), Ct)));
    }

    private static async IAsyncEnumerable<long> Frames<TKey>(PrefixedScan<Call, TKey> groups)
    {
        await foreach (Frame frame in groups.Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Count(), g.Ending.Sum(r => r.Value))).As<Frame>().ToRecordsAsync(Ct))
        {
            HashCode code = default;
            foreach (string name in frame.Path)
            {
                code.Add(name);
            }

            code.Add((frame.Rows, frame.Total, frame.EndingRows, frame.Self));
            yield return code.ToHashCode();
        }
    }

    private static async IAsyncEnumerable<long> Pairs(IAsyncEnumerable<Placed> frames)
    {
        await foreach (Placed frame in frames)
        {
            HashCode code = default;
            foreach ((string name, int line) in frame.Path.ToArray().Zip(frame.Lines.ToArray()))
            {
                code.Add((name, line));
            }

            code.Add((frame.Total, frame.Self));
            yield return code.ToHashCode();
        }
    }

    private static async Task<long> SumAsync(IAsyncEnumerable<long> codes)
    {
        long sum = 0;
        await foreach (long code in codes)
        {
            sum += code;
        }

        return sum;
    }

    private static async Task<long> InOrderAsync(IAsyncEnumerable<long> codes)
    {
        long sum = 0;
        await foreach (long code in codes)
        {
            sum = unchecked((sum * 31) + code);
        }

        return sum;
    }

    /// <summary>The same calls, some and ten times as many: a few roots, then names nearly each path meets alone.</summary>
    public sealed class Files : IAsyncLifetime
    {
        private readonly string _directory = TestScratch.Create("vorticity-prefix-spill-");

        internal string FewPath => Path.Combine(_directory, "few.vortex");

        internal string ManyPath => Path.Combine(_directory, "many.vortex");

        public async ValueTask InitializeAsync()
        {
            await WriteAsync(FewPath, Few);
            await WriteAsync(ManyPath, Many);
        }

        private static async Task WriteAsync(string path, int count)
        {
            Random random = new Random(7);
            await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Call>(path, new VortexWriteOptions { BlockRows = 4_096, ChunkTargetBytes = 128 << 10 });
            Call[] rows = new Call[10_000];
            for (int at = 0; at < count; at += rows.Length)
            {
                for (int i = 0; i < rows.Length; i++)
                {
                    int depth = random.Next(12);
                    string[] stack = new string[depth];
                    int[] lines = new int[depth];
                    for (int d = 0; d < depth; d++)
                    {
                        stack[depth - 1 - d] = $"module{d}.function{random.Next(d < 3 ? 4 : 5_000)}";
                        lines[depth - 1 - d] = random.Next(3);
                    }

                    rows[i] = new Call(stack, lines, random.Next(1_000));
                }

                await writer.WriteAsync<Call>(rows, Ct);
            }

            await writer.CompleteAsync(Ct);
        }

        public ValueTask DisposeAsync()
        {
            Refusals.DeleteDirectory(_directory);
            return ValueTask.CompletedTask;
        }
    }

    [VortexRecord]
    public partial record struct Call(string[] Stack, int[] Lines, long Value);

    [VortexRecord]
    public partial record struct Frame(string[] Path, long Rows, long Total, long EndingRows, long Self);

    [VortexRecord]
    public partial record struct Placed(ReadOnlyMemory<string> Path, ReadOnlyMemory<int> Lines, long Total, long Self);
}
