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
    private const int Together = 8;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
        ["of a result"] = file => SumAsync(
            file.Scan<Hit>().GroupBy(h => (h.Tenant, h.Url)).Select(g => (g.Key.Tenant, g.Key.Url, g.Count())).As<ByUrl>()
                .GroupBy(t => t.Url).Select(g => (g.Key, g.Sum(t => t.Count))).As<Users>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Count, t.Tenant.Length)),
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
                    foreach (int kib in (int[])[4_096, 1_024])
                    {
                        cases.Add(question, degree, kib);
                    }
                }
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task QuestionsThatShareABudgetTooSmallForThemAllAnswer(string question, int degree, int kib)
    {
        Func<VortexFile, Task<long>> ask = s_questions[question];
        long expected = await files.AloneAsync(question, ask);
        QueryMemoryBudget budget = new QueryMemoryBudget((long)kib << 10);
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
                await using VortexFile file = await session.OpenAsync(files.Path, cancellationToken: Ct);
                long[] answers = await Task.WhenAll(Enumerable.Range(0, Together).Select(_ => Task.Run(() => ask(file), Ct))).WaitAsync(TimeSpan.FromMinutes(3), Ct);
                Assert.All(answers, answer => Assert.Equal(expected, answer));
            }

            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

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

        internal async Task<long> AloneAsync(string question, Func<VortexFile, Task<long>> ask)
        {
            await _asking.WaitAsync(Ct);
            try
            {
                if (!_alone.TryGetValue(question, out long answer))
                {
                    await using VortexSession session = VortexSession.Create(static options => options.MemoryBudget = new QueryMemoryBudget(1L << 30));
                    await using VortexFile file = await session.OpenAsync(Path, cancellationToken: Ct);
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
    public partial record struct Median(long User, double? Bytes);
}
