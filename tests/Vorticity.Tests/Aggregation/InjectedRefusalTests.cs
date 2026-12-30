// Queries whose takes of memory are refused at random, at the paths a budget with no room refuses them on: each ends with
// the answer it gives unrefused, spilled or turned to the core, and gives back every byte it reserved and every part it
// spilled, and no block twice (the pool refuses one given back while it keeps it, in tests). A group by prefixes, which
// keeps its prefixes in memory, may end with a VortexMemoryException. A budget set just short of a peak refuses the same few takes run after run; drawn at
// random, a refusal lands on a table's growth, a lane's spill, a question's first block, a sort's second.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class InjectedRefusalTests
{
    private const int Rows = 30_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<int, int> Draws => new TheoryData<int, int>
    {
        { 1, 2 },
        { 1, 7 },
        { 1, 50 },
        { 4, 2 },
        { 4, 7 },
        { 4, 50 },
    };

    [Theory]
    [MemberData(nameof(Draws))]
    public async Task AGroupByRefusedAtRandomAnswersAndHoldsNothing(int degree, int oneIn)
    {
        string path = await WriteAsync();
        try
        {
            await DrawnAsync(degree, oneIn, path, mayBeRefused: false, query: async file =>
            {
                Dictionary<string, (long, long)> answers = [];
                await foreach (NameTotal total in file.Scan<Row>().GroupBy(r => r.Name).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value)))
                    .As<NameTotal>().ToRecordsAsync(Ct))
                {
                    answers.Add(total.Name, (total.Count, total.Total));
                }

                return string.Join('\n', answers.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key} {a.Value}"));
            });
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [MemberData(nameof(Draws))]
    public async Task AGroupByPrefixesRefusedAtRandomAnswersAndHoldsNothing(int degree, int oneIn)
    {
        string path = await WriteAsync();
        try
        {
            await DrawnAsync(degree, oneIn, path, mayBeRefused: false, query: async file =>
            {
                List<string> frames = [];
                await foreach (Frame frame in file.Scan<Row>().GroupByPrefixes(r => r.Stack, ListEnd.Last)
                    .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Count(), g.Ending.Sum(r => r.Value)))
                    .As<Frame>().ToRecordsAsync(Ct))
                {
                    frames.Add($"{string.Join('/', frame.Path.ToArray())} {frame.Rows} {frame.Total} {frame.EndingRows} {frame.Self}");
                }

                frames.Sort(StringComparer.Ordinal);
                return string.Join('\n', frames);
            });
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// A heap that runs out as a part's groups are read back from the scratch, on an object no budget counts, has the part give
    /// back what it holds and start again, as a budget that refuses it does: the group by failed by an
    /// <see cref="OutOfMemoryException"/>, one of 320 that ran 32 at once in a gibibyte.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task APartReadBackStartsAgainOnceTheHeapRunsOut(int degree)
    {
        string path = await WriteAsync();
        try
        {
            string expected = await RunAsync(degree, path, NamesAsync, refusals: null);
            long refused = 0;
            for (int seed = 0; seed < 6; seed++)
            {
                QueryMemoryBudget budget = new QueryMemoryBudget(1L << 20);
                string scratch = TestScratch.Create("vorticity-refused-");
                try
                {
                    using InjectedRefusals refusals = InjectedRefusals.Arm(1_000, seed, heap: true);
                    Assert.Equal(expected, await RunAsync(degree, path, NamesAsync, refusals, budget, scratch));
                    refused += refusals.HeapFailed;
                    Assert.Equal(0, budget.ReservedBytes);
                    Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
                }
                finally
                {
                    Directory.Delete(scratch, recursive: true);
                }
            }

            Assert.True(refused > 0, "the heap never ran out: no part was read back");
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        static async Task<string> NamesAsync(VortexFile file)
        {
            List<string> answers = [];
            await foreach (NameTotal total in file.Scan<Row>().GroupBy(r => r.Name).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value)))
                .As<NameTotal>().ToRecordsAsync(Ct))
            {
                answers.Add($"{total.Name} {total.Count} {total.Total}");
            }

            answers.Sort(StringComparer.Ordinal);
            return string.Join('\n', answers);
        }
    }

    /// <summary>
    /// The query run unrefused, then under twenty seeds of refusals one take in <paramref name="oneIn"/>: each run gives the
    /// same answer, or a <see cref="VortexMemoryException"/> when it <paramref name="mayBeRefused"/>, reserves nothing once it
    /// ended, and leaves its scratch empty.
    /// </summary>
    private static async Task DrawnAsync(int degree, int oneIn, string path, bool mayBeRefused, Func<VortexFile, Task<string>> query)
    {
        string expected = await RunAsync(degree, path, query, refusals: null);
        List<string> wrong = [];
        long refused = 0;
        int answered = 0;
        int refusedRuns = 0;
        for (int seed = 0; seed < 20; seed++)
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(1L << 30);
            string scratch = TestScratch.Create("vorticity-refused-");
            try
            {
                using InjectedRefusals refusals = InjectedRefusals.Arm(oneIn, seed);
                try
                {
                    string answer = await RunAsync(degree, path, query, refusals, budget, scratch);
                    answered++;
                    if (answer != expected)
                    {
                        wrong.Add($"seed {seed}: an answer other than the unrefused one");
                    }
                }
                catch (VortexMemoryException) when (mayBeRefused)
                {
                    // A refusal the query could not turn: the answer a budget with no room gives.
                    refusedRuns++;
                }
                catch (Exception error)
                {
                    wrong.Add($"seed {seed}: {error.GetType().Name}: {error.Message}");
                }

                refused += refusals.Refused;
                if (budget.ReservedBytes != 0)
                {
                    wrong.Add($"seed {seed}: {budget.ReservedBytes:N0} bytes still reserved");
                }

                if (Directory.EnumerateFileSystemEntries(scratch).Any())
                {
                    wrong.Add($"seed {seed}: spilled parts left behind");
                }
            }
            finally
            {
                Directory.Delete(scratch, recursive: true);
            }
        }

        Assert.Empty(wrong);
        Assert.True(refused > 0, "no take was refused: the refusals did not reach the query");
        TestContext.Current.SendDiagnosticMessage($"one in {oneIn} at {degree}: {refused} takes refused, {answered} runs answered, {refusedRuns} refused");
    }

    private static async Task<string> RunAsync(
        int degree, string path, Func<VortexFile, Task<string>> query, InjectedRefusals? refusals, QueryMemoryBudget? budget = null, string? scratch = null)
    {
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MemoryBudget = budget ?? new QueryMemoryBudget(1L << 30);
            if (scratch is not null)
            {
                options.ScratchDirectory = scratch;
            }
        });

        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        return await query(file);
    }

    /// <summary>
    /// The rows: a name among 12 000, so that a lane's table grows many times, a stack of up to twelve frames whose
    /// prefixes number in the thousands, and a value.
    /// </summary>
    private static async Task<string> WriteAsync()
    {
        Random random = new Random(5);
        Row[] rows = new Row[Rows];
        for (int i = 0; i < rows.Length; i++)
        {
            int depth = random.Next(20) == 0 ? 0 : 1 + random.Next(12);
            string[] stack = new string[depth];
            int node = random.Next(3);
            for (int d = 0; d < depth; d++)
            {
                node = (node * 7) + random.Next(Math.Max(1, 4 - (d / 3)));
                stack[depth - 1 - d] = $"f{d}.{node % 97}";
            }

            rows[i] = new Row($"name-{random.Next(12_000):D5}", stack, 1 + random.Next(1_000));
        }

        string directory = Path.Combine(AppContext.BaseDirectory, "injected-refusals");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"rows-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");

        // Small chunks, so that the scan is cut into parts that several lanes fold.
        VortexWriteOptions options = new VortexWriteOptions { BlockRows = 1_024, ChunkTargetBytes = 32 << 10 };
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path, options))
        {
            await writer.WriteAsync<Row>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        return path;
    }

    [VortexRecord]
    public partial record struct Row(string Name, string[] Stack, long Value);

    [VortexRecord]
    public partial record struct NameTotal(string Name, long Count, long Total);

    [VortexRecord]
    public partial record struct Frame(ReadOnlyMemory<string> Path, long Rows, long Total, long EndingRows, long Self);
}
