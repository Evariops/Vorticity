// No question fails for want of memory: every one of them, its takes refused at random on every path a budget with no room
// refuses them on, waits, takes less at a time or writes to the scratch, and gives the answer it gives unrefused.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed class NeverRefusedTests(MemoryWallTests.Files files) : IClassFixture<MemoryWallTests.Files>
{
    /// <summary>
    /// The takes refused, one in so many of those within the budget's ceiling, and of those past it too, as in a process with
    /// no room of its own: under a budget that holds every question, then under one that few fit in.
    /// </summary>
    private static readonly (int OneIn, bool Past, long Budget)[] s_draws =
    [
        (2, false, 1L << 30), (7, false, 1L << 30), (2, true, 1L << 30), (50, true, 1L << 30),
        (3, false, 4L << 20), (3, true, 4L << 20), (20, true, 4L << 20),
    ];

    /// <summary>What the wall's questions leave out: rows as they are, some of them, the last ones first.</summary>
    private static readonly Dictionary<string, Func<VortexFile, Task<long>>> s_rows = new Dictionary<string, Func<VortexFile, Task<long>>>
    {
        ["rows"] = file => SumAsync(file.Scan<MemoryWallTests.Row>()),
        ["rows of a text"] = file => SumAsync(file.Scan<MemoryWallTests.Row>().Where(r => r.Text.StartsWith("/items/a"))),
        ["last rows"] = file => OrderedAsync(file.Scan<MemoryWallTests.Row>().OrderByDescending(r => r.Rank).Select(r => (r.Number, r.Text)).Take(20_000).As<MemoryWallTests.Greatest>()),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, int> Cases
    {
        get
        {
            TheoryData<string, int> cases = [];
            foreach (string question in s_rows.Keys.Concat(MemoryWallTests.s_questions.Keys))
            {
                cases.Add(question, 1);
                cases.Add(question, 4);
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task EveryQuestionAnswersWhateverItIsRefused(string question, int degree)
    {
        Func<VortexFile, Task<long>> ask = s_rows.GetValueOrDefault(question) ?? MemoryWallTests.s_questions[question];
        long expected = await AskAsync(ask, 4, new QueryMemoryBudget(2L << 30), scratch: null);
        List<string> wrong = [];
        long refused = 0;
        for (int seed = 0; seed < s_draws.Length; seed++)
        {
            (int oneIn, bool past, long bytes) = s_draws[seed];
            string draw = $"one in {oneIn}{(past ? ", past the ceiling too" : "")}, seed {seed}, under {bytes >> 20} MiB";
            QueryMemoryBudget budget = new QueryMemoryBudget(bytes);
            string scratch = TestScratch.Create("vorticity-never-refused-");
            try
            {
                using InjectedRefusals refusals = InjectedRefusals.Arm(oneIn, seed, past);
                long answer = await AskAsync(ask, degree, budget, scratch);
                refused += refusals.Refused;
                if (answer != expected)
                {
                    wrong.Add($"{draw}: another answer");
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                wrong.Add($"{draw}: {error}");
            }

            if (budget.ReservedBytes != 0 || Directory.EnumerateFileSystemEntries(scratch).Any())
            {
                wrong.Add($"{draw}: {budget.ReservedBytes:N0} bytes still reserved, or parts left on the scratch");
            }

            Directory.Delete(scratch, recursive: true);
        }

        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
        Assert.True(refused > 0, "no take was refused: the refusals did not reach the question");
    }

    private static async Task<long> SumAsync(Scan<MemoryWallTests.Row> rows)
    {
        long sum = 0;
        await foreach (MemoryWallTests.Row row in rows.ToRecordsAsync(Ct))
        {
            sum = unchecked(sum + (row.Number * row.Bytes) + row.Text.Length);
        }

        return sum;
    }

    private static async Task<long> OrderedAsync(Scan<MemoryWallTests.Greatest> rows)
    {
        long sum = 0;
        await foreach (MemoryWallTests.Greatest row in rows.ToRecordsAsync(Ct))
        {
            sum = unchecked((sum * 31) + row.Number + row.Text.Length);
        }

        return sum;
    }

    private async Task<long> AskAsync(Func<VortexFile, Task<long>> ask, int degree, QueryMemoryBudget budget, string? scratch)
    {
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MemoryBudget = budget;
            if (scratch is not null)
            {
                options.ScratchDirectory = scratch;
            }
        });
        await using VortexFile file = await session.OpenAsync(files.FewPath, cancellationToken: Ct);
        return await ask(file);
    }
}
