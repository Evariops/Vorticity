using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Vorticity.Parquet;
using Xunit;

namespace Vorticity.Tests.Scan;

/// <summary>The most frequent values of a column (<see cref="Scan{TRecord}.MostFrequentAsync{T}"/>), against the values counted in memory.</summary>
public sealed partial class FrequentValuesTests
{
    private const int Count = 400_000;

    /// <summary>The values a lane's table keeps when it forgets the rarest.</summary>
    private const int Kept = 16_384;

    private static readonly Lazy<Event[]> s_rows = new Lazy<Event[]>(Rows);

    private static readonly Lazy<Task<(string Vortex, string Parquet)>> s_files = new Lazy<Task<(string, string)>>(WriteAsync);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Texts of a hundred thousand values, a few of many rows and most of one or two; numbers as many, floats with NaN among them;
    /// and a column of few values. The same answer at any degree, whatever the memory, exact but for the values of too few rows.
    /// </summary>
    [Theory]
    [InlineData(1, 1L << 30, false)]
    [InlineData(8, 1L << 30, false)]
    [InlineData(8, 1L << 30, true)]
    [InlineData(4, 8L << 20, false)]
    public async Task TheMostFrequentValuesAreCountedExactly(int degree, long budget, bool parquet)
    {
        (string vortex, string columnar) = await s_files.Value;
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MemoryBudget = Budgets.Of(budget);
        });
        await using VortexFile file = await session.OpenAsync(vortex, cancellationToken: Ct);
        await using ParquetFile rows = await ParquetFile.OpenAsync(columnar, ParquetOpenOptions.Default, session, Ct);
        Func<Scan<Event>> scan = parquet ? () => rows.Scan<Event>() : () => file.Scan<Event>();

        Check(e => e.Text, 10, await scan().MostFrequentAsync(e => e.Text, 10, Ct));
        Check(e => e.Text, 5_000, await scan().MostFrequentAsync(e => e.Text, 5_000, Ct));
        Check(e => e.Number, 10, await scan().MostFrequentAsync(e => e.Number, 10, Ct));
        Check(e => e.Ratio, 20, await scan().MostFrequentAsync(e => e.Ratio, 20, Ct));
        Check(e => e.Kind, 3, await scan().MostFrequentAsync(e => e.Kind, 3, Ct));
        Check(e => e.Kind, 100, await scan().MostFrequentAsync(e => e.Kind, 100, Ct));
        Check(e => e.Text, 10, await scan().Where(e => e.Kind == 2).MostFrequentAsync(e => e.Text, 10, Ct), e => e.Kind == 2);
    }

    /// <summary>
    /// Questions at once under a budget too small for their tables, which go to disk at any time: while a lane waits for its turn to
    /// forget its rarest values, too, and its table then holds fewer than it keeps.
    /// </summary>
    [Fact]
    public async Task QuestionsThatShareTooLittleMemoryAnswerAlike()
    {
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = 4;
            options.MemoryBudget = Budgets.Of(8L << 20);
        });
        await using VortexFile file = await session.OpenAsync((await s_files.Value).Vortex, cancellationToken: Ct);
        for (int seed = 1; seed <= 3; seed++)
        {
            using InjectedRefusals refusals = InjectedRefusals.Arm(oneIn: 1 + (seed * 2), seed);
            Task<FrequentValues<string?>>[] asked = [.. Enumerable.Range(0, 4).Select(_ => Task.Run(async () => await file.Scan<Event>().MostFrequentAsync(e => e.Text, 10, Ct), Ct))];
            foreach (FrequentValues<string?> found in await Task.WhenAll(asked))
            {
                Check(e => e.Text, 10, found);
            }
        }
    }

    /// <summary>The count at a place, against a sort: of few rows, of many, as many large ones as the place or more, and fewer counts than it.</summary>
    [Fact]
    public void TheCountAtAPlaceIsThatOfASort()
    {
        Random random = new Random(7);
        foreach (int length in (int[])[0, 1, 99, 100, 101, 5_000])
        {
            foreach (int most in (int[])[1, 3, 200, 100_000])
            {
                long[] counts = [.. Enumerable.Range(0, length).Select(_ => 1L + random.Next(most))];
                long expected = length > 100 ? counts.OrderDescending().ElementAt(100) : 0;
                Assert.Equal(expected, AggregationPartition.RankedAt(counts, rank: 100));
            }
        }
    }

    /// <summary>A column whose values are all rare tells none of them, and how many rows one may have; so does an empty scan.</summary>
    [Fact]
    public async Task ValuesOfTooFewRowsAreLeftOut()
    {
        await using VortexFile file = await VortexFile.OpenAsync((await s_files.Value).Vortex, Ct);
        FrequentValues<long> ids = await file.Scan<Event>().MostFrequentAsync(e => e.Id, 10, Ct);
        Assert.Empty(ids.Values);
        Assert.Equal((Count, Count / Kept), (ids.Rows, ids.MostLeftOut));

        FrequentValues<string?> none = await file.Scan<Event>().Where(e => e.Id < 0).MostFrequentAsync(e => e.Text, 10, Ct);
        Assert.Empty(none.Values);
        Assert.Equal((0, 0), (none.Rows, none.MostLeftOut));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await file.Scan<Event>().MostFrequentAsync(e => e.Text, 0, Ct));
    }

    /// <summary>The result of a question is read once, and answers as a file does.</summary>
    [Fact]
    public async Task AResultIsReadOnce()
    {
        await using VortexFile file = await VortexFile.OpenAsync((await s_files.Value).Vortex, Ct);
        Scan<Event> result = file.Scan<Event>().Select(e => (e.Id, e.Text, e.Number, e.Ratio, e.Kind)).As<Event>();
        Check(e => e.Text, 10, await result.MostFrequentAsync(e => e.Text, 10, Ct));
    }

    private static void Check<T>(Func<Event, T> value, int count, FrequentValues<T> found, Func<Event, bool>? filter = null)
    {
        Event[] rows = [.. s_rows.Value.Where(filter ?? (static _ => true))];
        FrequentValue<T>[] all = [.. rows.Where(e => value(e) is not null).GroupBy(value).Select(g => new FrequentValue<T>(g.Key, g.Count()))];
        long floor = all.Length + (rows.Any(e => value(e) is null) ? 1 : 0) <= Kept ? 0 : rows.Length / Kept;
        Comparer<T> order = Comparer<T>.Create((a, b) => a is string x && b is string y ? string.CompareOrdinal(x, y) : LastNaN(a, b));
        FrequentValue<T>[] expected = [.. all.Where(v => v.Count > floor).OrderByDescending(v => v.Count).ThenBy(v => v.Value, order).Take(count)];
        Assert.Equal(expected, found.Values);
        Assert.Equal((rows.Length, expected.Length == count ? expected[^1].Count : floor), (found.Rows, found.MostLeftOut));

        static int LastNaN(T a, T b) =>
            a is double x && b is double y && double.IsNaN(x) != double.IsNaN(y) ? (double.IsNaN(x) ? 1 : -1) : Comparer<T>.Default.Compare(a, b);
    }

    private static Event[] Rows()
    {
        Random random = new Random(19);
        return [.. Enumerable.Range(0, Count).Select(id =>
        {
            // A few values take most rows, the others one or two each.
            int rank = random.Next(3) == 0 ? (int)(Math.Pow(random.NextDouble(), 4) * 2_000) : random.Next(200_000);
            return new Event(
                id, id % 97 == 5 ? null : $"/page/{rank}", (rank * 7_919_317L) - 400_000_000_000L, random.Next(40) == 0 ? double.NaN : rank / 8.0, random.Next(20));
        })];
    }

    private static async Task<(string Vortex, string Parquet)> WriteAsync()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-frequent-{Guid.NewGuid():N}");
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            System.IO.File.Delete(path + ".vortex");
            System.IO.File.Delete(path + ".parquet");
        };
        await using (VortexFileWriter vortex = VortexSession.Default.CreateWriter<Event>(path + ".vortex"))
        {
            await vortex.WriteAsync<Event>(s_rows.Value, CancellationToken.None);
            await vortex.CompleteAsync(CancellationToken.None);
        }

        await using ParquetFileWriter parquet = VortexSession.Default.CreateParquetWriter<Event>(path + ".parquet");
        await parquet.WriteAsync<Event>(s_rows.Value, CancellationToken.None);
        await parquet.CompleteAsync(CancellationToken.None);
        return (path + ".vortex", path + ".parquet");
    }

    [VortexRecord]
    public partial record struct Event(long Id, string? Text, long Number, double Ratio, int Kind);
}
