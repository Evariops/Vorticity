// Questions asked together under one budget that holds none of them whole: each ends with the answer it gives alone, later,
// where one that met a budget the others held failed; and nothing stays reserved nor in the scratch once they ended.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class ScarceMemoryTests(ScarceMemoryTests.Files files) : IClassFixture<ScarceMemoryTests.Files>
{
    private const int Rows = 120_000;

    // Enough values, nearly all new to their group, for the lanes to lay their pairs as they come.
    private const int ManyRows = 400_000;
    private const int Together = 8;

    // Long past what the slowest takes on the slowest runner; one that takes longer says what it spent, and is stopped.
    private static readonly TimeSpan s_longest = TimeSpan.FromMinutes(3);

    // One that takes longer than that tells what it spent though it ends.
    private static readonly TimeSpan s_long = TimeSpan.FromSeconds(5);

    // What stops the questions of the test that runs: left to run past its end, they would slow every test after it.
    private static readonly AsyncLocal<CancellationToken?> s_stop = new AsyncLocal<CancellationToken?>();

    private static CancellationToken Ct => s_stop.Value ?? TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, Func<VortexFile, Task<long>>> s_questions = new Dictionary<string, Func<VortexFile, Task<long>>>
    {
        ["numbers"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => h.User).Select(g => (g.Key, g.Count(), g.Sum(h => h.Bytes))).As<ByUser>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.User, t.Count, t.Bytes)),
        ["composite"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => (h.Tenant, h.Url)).Select(g => (g.Key.Tenant, g.Key.Url, g.Count())).As<ByUrl>().ToRecordsAsync(Ct),
            static t => (t.Tenant.Length * 31L) + (t.Url.Length * t.Count)),
        ["sorted"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => h.User).OrderByDescending(g => g.Sum(h => h.Bytes))
                .Select(g => (g.Key, g.Count(), g.Sum(h => h.Bytes))).As<ByUser>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.User, t.Count, t.Bytes)),
        ["distinct count"] = async file => await file.Scan<Hit>().CountDistinctAsync(h => h.User, Ct),
        ["distinct counts"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => h.Tenant).Select(g => (g.Key, g.CountDistinct(h => h.User))).As<Users>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Count, t.Tenant.Length)),
        ["quantiles"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => h.User).Select(g => (g.Key, g.Quantile(h => h.Bytes, 0.5))).As<Median>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.User, t.Bytes)),
        ["distinct"] = file => SumAsync(file.Scan<Hit>().Select(h => h.User).Distinct().ToValuesAsync(Ct), static user => user),
        ["rows of a maximum"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => h.Url).Select(g => (g.Key, g.MaxBy(h => h.User).User)).As<LastUser>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.User, t.Url.Length)),
        ["of a result"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => (h.Tenant, h.Url)).Select(g => (g.Key.Tenant, g.Key.Url, g.Count())).As<ByUrl>()
                .GroupBy(t => t.Url).Select(g => (g.Key, g.Sum(t => t.Count))).As<Users>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Count, t.Tenant.Length)),
        ["points in order"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => h.Url).Select(g => (g.Key, g.OrderedBy(h => h.Bytes).Increase(h => h.User))).As<LastUser>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.User, t.Url.Length)),
        ["approximate counts"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => h.Url).Select(g => (g.Key, g.ApproximateCountDistinct(h => h.User))).As<Users>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Count, t.Tenant.Length)),
        ["greatest texts"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => h.User).Select(g => (g.Key, g.Max(h => h.Url))).As<UrlOf>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.User, t.Url.Length, t.Url[^1])),
        ["first rows"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => h.User).Select(g => (g.Key, g.First().Url)).As<UrlOf>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.User, t.Url.Length, t.Url[^1])),
        ["first keys"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => h.User).OrderBy(g => g.Key).Take(40_000).Select(g => (g.Key, g.Count(), g.Sum(h => h.Bytes))).As<ByUser>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.User, t.Count, t.Bytes)),
        ["heaviest texts"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => h.Url).OrderByDescending(g => g.Sum(h => h.Bytes)).ThenBy(g => g.Key).Take(100).Select(g => (g.Key, g.Count())).As<Users>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Count, t.Tenant.Length)),
        ["keys of a result"] = async file =>
        {
            long sum = 0;
            await using KeyCursor<long> cursor = await file.Scan<Hit>().GroupBy(h => h.User).Select(g => (g.Key, g.Count(), g.Sum(h => h.Bytes))).As<ByUser>().Keys(t => t.Bytes).OpenAsync(Ct);
            for (bool at = await cursor.SeekFirstAsync(Ct); at; at = await cursor.NextAsync(Ct))
            {
                sum = (sum * 31) + cursor.Key;
            }

            return sum;
        },
        ["texts of a result"] = async file =>
        {
            long sum = 0;
            await using KeyCursor<string> cursor = await file.Scan<Hit>().GroupBy(h => h.Url).Select(g => (g.Key, g.Count())).As<Users>().Keys(t => t.Tenant).OpenAsync(Ct);
            for (bool at = await cursor.SeekFirstAsync(Ct); at; at = await cursor.NextAsync(Ct))
            {
                sum = (sum * 31) + cursor.Key[^1];
            }

            return sum;
        },
    };

    public static TheoryData<string, int, int> Cases
    {
        get
        {
            TheoryData<string, int, int> cases = [];
            foreach (string question in s_questions.Keys)
            {
                foreach (int degree in (int[])[1, 4])
                {
                    foreach (int kib in (int[])[4_096, 16_384])
                    {
                        cases.Add(question, degree, kib);
                    }
                }
            }

            return cases;
        }
    }

    public static TheoryData<string, int, int> Limits => At(48, 32);

    /// <summary>Limits that leave, once a third of them is gone, what <see cref="Limits"/> holds the questions to.</summary>
    public static TheoryData<string, int, int> Falling => At(72, 48);

    private static TheoryData<string, int, int> At(params int[] limits)
    {
        TheoryData<string, int, int> cases = [];
        foreach (string question in s_questions.Keys)
        {
            foreach (int mib in limits)
            {
                cases.Add(question, 4, mib);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public Task QuestionsThatShareABudgetTooSmallForThemAllAnswer(string question, int degree, int kib) =>
        AnswerAsync(question, degree, Budgets.Of((long)kib << 10));

    /// <summary>
    /// Under a limit, as a process's: a budget of no ceiling of its own under one that is passed by a sixteenth at most. What a question takes to write its groups to the scratch waits its turn as well, or no memory would come back.
    /// </summary>
    [Theory]
    [MemberData(nameof(Limits))]
    public Task QuestionsThatShareALimitNoneMayPassAnswer(string question, int degree, int mib) =>
        AnswerAsync(question, degree, Budgets.Of(long.MaxValue / 4, Budgets.Of((long)mib << 20, process: null)));

    public static TheoryData<string, int> Alone
    {
        get
        {
            TheoryData<string, int> cases = [];
            foreach (string question in s_questions.Keys.Append("distinct counts laid"))
            {
                cases.Add(question, 1);
                cases.Add(question, 4);
            }

            return cases;
        }
    }

    /// <summary>
    /// A question alone under a limit the rest of the process holds all but 4 MiB of, from before its first row to after its
    /// last: nothing would make room, and it answers with that.
    /// </summary>
    [Theory]
    [MemberData(nameof(Alone))]
    public async Task AQuestionAnswersThoughOthersHoldNearlyAllOfTheLimit(string question, int degree)
    {
        QueryMemoryBudget limit = Budgets.Of(48L << 20, process: null);

        // A 32-bit process reads the file by copy, in blocks of up to 4 MiB.
        long held = (Environment.Is64BitProcess ? 44L : 36L) << 20;
        using IDisposable others = Budgets.Press(limit, held);
        await AnswerAsync(question, degree, Budgets.Of(long.MaxValue / 4, limit), together: 1);
        Assert.Equal(held, limit.ReservedBytes);
    }

    /// <summary>
    /// Under a limit that falls by a third as a first question waits, as a process's does when the rest of its memory grows: the questions hold
    /// more than what is left then, and what those that wait can write to the scratch is all that makes room for the first of them.
    /// </summary>
    [Theory]
    [MemberData(nameof(Falling))]
    public async Task QuestionsWhoseLimitFallsUnderWhatTheyHoldAnswer(string question, int degree, int mib)
    {
        QueryMemoryBudget limit = Budgets.Of((long)mib << 20, process: null);
        QueryMemoryBudget budget = Budgets.Of(long.MaxValue / 4, limit);
        long rest = limit.CeilingBytes / 3;
        using CancellationTokenSource answered = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task<IDisposable?> falls = Task.Run(async () =>
        {
            while (limit.Engine.State.Waits == 0)
            {
                if (answered.IsCancellationRequested)
                {
                    return null;
                }

                await Task.Yield();
            }

            return Budgets.Press(limit, rest);
        });
        await AnswerAsync(question, degree, budget);
        await answered.CancelAsync();
        using IDisposable? fell = await falls;
        Assert.Equal(fell is null ? 0 : rest, limit.ReservedBytes);
    }

    private async Task AnswerAsync(string question, int degree, QueryMemoryBudget budget, int together = Together)
    {
        bool laid = question == "distinct counts laid";
        Func<VortexFile, Task<long>> ask = laid ? LaidCountsAsync : s_questions[question];
        string path = laid ? files.ManyPath : files.Path;
        long expected = await files.AloneAsync(question, path, ask);
        string scratch = TestScratch.Create("vorticity-scarce-");
        try
        {
            await using (VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            }))
            {
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                long[] answers = await TogetherAsync(() => ask(file), together, $"{question} at {degree} under {(budget.CeilingBytes < 1L << 40 ? $"{budget.CeilingBytes >> 10} KiB" : "a limit it shares")}");
                Assert.All(answers, answer => Assert.Equal(expected, answer));
            }

            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Refusals.DeleteDirectory(scratch);
        }
    }

    /// <summary>The answers of a question asked <paramref name="together"/> times at once; past <see cref="s_longest"/>, what they spent, once they are stopped.</summary>
    private static async Task<long[]> TogetherAsync(Func<Task<long>> ask, int together, string named)
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        s_stop.Value = stop.Token;
        Spent spent = new Spent();
        Task<long[]> asked = Task.WhenAll(Enumerable.Range(0, together).Select(_ => Task.Run(ask, stop.Token)));
        try
        {
            long[] answers = await asked.WaitAsync(s_longest, TestContext.Current.CancellationToken);
            if (spent.Elapsed > s_long)
            {
                Console.Out.Write($"SCARCE {named}: {spent}\n");
            }

            return answers;
        }
        catch (TimeoutException)
        {
            string told = spent.ToString();
            await stop.CancelAsync();
            Exception? ended = await Record.ExceptionAsync(() => asked.WaitAsync(s_longest / 6, TestContext.Current.CancellationToken));
            throw new TimeoutException($"{named}: {told}; {(ended is TimeoutException ? "still going on once stopped" : "ended once stopped")}.");
        }
    }

    private static Task<long> LaidCountsAsync(VortexFile file) => SumAsync(
        file.Scan<Seen>().GroupBy(s => s.Of).Select(g => (g.Key, g.CountDistinct(s => s.Value))).As<SeenBy>().ToRecordsAsync(Ct),
        static t => HashCode.Combine(t.Of, t.Values));

    private static async Task<long> SumAsync<T>(IAsyncEnumerable<T> rows, Func<T, long> value)
    {
        long sum = 0;
        await foreach (T row in rows)
        {
            sum += value(row);
        }

        return sum;
    }

    /// <summary>The rows, written once, and each question's answer with no budget in its way.</summary>
    public sealed class Files : IAsyncLifetime
    {
        private readonly string _directory = TestScratch.Create("vorticity-scarce-rows-");
        private readonly SemaphoreSlim _asking = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, long> _alone = [];

        internal string Path => System.IO.Path.Combine(_directory, "hits.vortex");

        internal string ManyPath => System.IO.Path.Combine(_directory, "many.vortex");

        internal async Task<long> AloneAsync(string question, string path, Func<VortexFile, Task<long>> ask)
        {
            await _asking.WaitAsync(Ct);
            try
            {
                if (!_alone.TryGetValue(question, out long answer))
                {
                    await using VortexSession session = VortexSession.Create(static options => options.MemoryBudget = Budgets.Of(1L << 30));
                    await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                    answer = await ask(file);
                    _alone.Add(question, answer);
                }

                return answer;
            }
            finally
            {
                _asking.Release();
            }
        }

        public async ValueTask InitializeAsync()
        {
            Random random = new Random(11);
            Hit[] rows = new Hit[Rows];
            for (int i = 0; i < rows.Length; i++)
            {
                double tenant = random.NextDouble();
                rows[i] = new Hit($"tenant-{(int)(tenant * tenant * 200)}", $"/items/{random.Next(24_000):x}", random.NextInt64(1_000_000_000) % 84_000, random.Next(100_000));
            }

            VortexWriteOptions options = new VortexWriteOptions { BlockRows = 4_096, ChunkTargetBytes = 128 << 10 };
            await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Hit>(Path, options);
            await writer.WriteAsync<Hit>(rows, Ct);
            await writer.CompleteAsync(Ct);

            Seen[] seen = new Seen[ManyRows];
            for (int i = 0; i < seen.Length; i++)
            {
                seen[i] = new Seen(random.Next(200), random.NextInt64(long.MaxValue));
            }

            await using VortexFileWriter many = VortexSession.Default.CreateWriter<Seen>(ManyPath);
            await many.WriteAsync<Seen>(seen, Ct);
            await many.CompleteAsync(Ct);
        }

        public ValueTask DisposeAsync()
        {
            _asking.Dispose();
            Directory.Delete(_directory, recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    [VortexRecord]
    public partial record struct Hit(string Tenant, string Url, long User, int Bytes);

    [VortexRecord]
    public partial record struct ByUser(long User, long Count, long Bytes);

    [VortexRecord]
    public partial record struct ByUrl(string Tenant, string Url, long Count);

    [VortexRecord]
    public partial record struct Users(string Tenant, long Count);

    [VortexRecord]
    public partial record struct Seen(int Of, long Value);

    [VortexRecord]
    public partial record struct SeenBy(int Of, long Values);

    [VortexRecord]
    public partial record struct LastUser(string Url, long? User);

    [VortexRecord]
    public partial record struct UrlOf(long User, string Url);

    [VortexRecord]
    public partial record struct Median(long User, double? Bytes);
}
