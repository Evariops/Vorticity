// The first rows of a file in the order of a column it neither lies in nor indexes: the same rows a sort of them all gives,
// from the column read alone, its zones of the best bound first, then the other columns at those rows.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Paging;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Scan;

public sealed partial class FileTopTests(FileTopTests.Files files) : IClassFixture<FileTopTests.Files>
{
    /// <summary>Enough for several pieces: fewer are read in one.</summary>
    private const int Rows = 300_000;

    [VortexRecord]
    public partial record struct Call(long Id, int Bucket, double Score, float? Rate, string? Name, decimal Price, DateTime At, long? Late);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1, true)]
    [InlineData(4, true)]
    [InlineData(4, false)]
    public async Task AWindowIsTheFirstRowsOfTheSort(int degree, bool statistics)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using VortexFile file = await session.OpenAsync(files.Path, cancellationToken: Ct);
        foreach ((int skip, int take) in (ValueTuple<int, int>[])[(0, 1), (0, 10), (5, 1_000), (0, 40_000)])
        {
            foreach (bool descending in (bool[])[false, true])
            {
                await SameAsync(file, statistics, c => c.Id, c => c.Id, Comparer<long>.Default, descending, skip, take);
                await SameAsync(file, statistics, c => c.Bucket, c => c.Bucket, Comparer<int>.Default, descending, skip, take);
                await SameAsync(file, statistics, c => c.Score, c => c.Score, s_nanLast, descending, skip, take);
                await SameAsync(file, statistics, c => c.Rate, c => c.Rate, Comparer<float?>.Default, descending, skip, take, c => c.Rate is null);
                await SameAsync(file, statistics, c => c.Name, c => c.Name, StringComparer.Ordinal, descending, skip, take, c => c.Name is null);
                await SameAsync(file, statistics, c => c.Price, c => c.Price, Comparer<decimal>.Default, descending, skip, take);
                await SameAsync(file, statistics, c => c.At, c => c.At, Comparer<DateTime>.Default, descending, skip, take);
                await SameAsync(file, statistics, c => c.Late, c => c.Late, Comparer<long?>.Default, descending, skip, take, c => c.Late is null);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AWindowOfFilteredRowsKeepsTheFilter(int degree)
    {
        Call[] rows = files.Calls;
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using VortexFile file = await session.OpenAsync(files.Path, cancellationToken: Ct);
        Assert.Equal(
            rows.Where(c => c.Bucket == 7).OrderByDescending(c => c.Id).Take(20),
            await ReadAsync(Whole(file.Scan<Call>().Where(c => c.Bucket == 7).OrderByDescending(c => c.Id)).Take(20)));
        Assert.Equal(
            rows.Where(c => c.Id > 5_000).OrderBy(c => c.Id).Take(20),
            await ReadAsync(Whole(file.Scan<Call>().Where(c => c.Id > 5_000).OrderBy(c => c.Id)).Take(20)));

        // Fewer rows than the window, none, and a range of rows whose ends lie inside blocks.
        long few = rows.Select(c => c.Id).Order().ElementAt(12);
        Assert.Equal(
            rows.Where(c => c.Id < few).OrderByDescending(c => c.Id),
            await ReadAsync(Whole(file.Scan<Call>().Where(c => c.Id < few).OrderByDescending(c => c.Id)).Take(20)));
        Assert.Empty(await ReadAsync(Whole(file.Scan<Call>().Where(c => c.Id < 0).OrderByDescending(c => c.Id)).Take(20)));
        Assert.Equal(
            rows[10_001..241_234].OrderBy(c => c.Name is null).ThenBy(c => c.Name, StringComparer.Ordinal).Take(50),
            await ReadAsync(Whole(file.Scan<Call>().Rows(new RowRange(10_001, 241_234)).OrderBy(c => c.Name)).Take(50)));
    }

    /// <summary>
    /// The latest rows of a file whose time climbs, but for a few late ones that no statistics call sorted: the zones of the
    /// greatest bounds alone are read, and the other columns at the window's rows.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task TheLatestRowsReadTheZonesThatHoldThem(int degree)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using VortexFile file = await session.OpenAsync(files.Path, cancellationToken: Ct);
        Projection latest = Whole(file.Scan<Call>().OrderByDescending(c => c.At)).Take(3);
        Assert.Equal(files.Calls.OrderByDescending(c => c.At).Take(3), await ReadAsync(latest));
        Assert.True(latest.Metrics.BlocksDecoded <= 6, $"{latest.Metrics.BlocksDecoded} blocks for the last three rows of {Rows}");
    }

    /// <summary>
    /// Two sources fill one top, as the members of a union do: the edge the first sets leaves the whole of the second out, by
    /// its statistics, where every row of it is past that edge; and the places are those of the whole.
    /// </summary>
    [Fact]
    public async Task ASourcePastTheEdgeAnotherSetIsNotRead()
    {
        await using VortexSession session = VortexSession.Create(static options => options.MaxDegreeOfParallelism = 1);
        await using VortexFile file = await session.OpenAsync(files.Path, cancellationToken: Ct);
        FileScanSource source = new FileScanSource(file);
        long[] best = [.. Enumerable.Range(0, Rows).OrderByDescending(i => files.Calls[i].At).Take(5).Select(static i => (long)i).Order()];
        using Work work = QueryMemoryBudget.Start(session);
        await using TopKeep top = new TopKeep(session, TopRows.TypeOf(source, "At"), descending: true, keep: 5, work);
        TopFeed feed = new TopFeed(top, "At", descending: true);

        // The later half of the rows first, then the earlier half as another source's, whose rows come before.
        RowRange later = new RowRange(Rows / 2, Rows);
        ScanCounters first = new ScanCounters();
        await TopRows.FillAsync(source, new ScanSpec { Rows = later, Work = work }, feed.At(1_000), first, Ct);
        await top.SettleAsync(Ct);
        Assert.True(first.BlocksDecoded > 0);
        ScanCounters second = new ScanCounters();
        await TopRows.FillAsync(source, new ScanSpec { Rows = new RowRange(0, Rows / 2), Work = work }, feed, second, Ct);
        Assert.Equal(0, second.BlocksDecoded);
        Assert.Equal(best.Select(static place => place + 1_000), await top.PlacesAsync(Ct));
    }

    /// <summary>NaN after every other number, as the order of a column places it.</summary>
    private static readonly Comparer<double> s_nanLast = Comparer<double>.Create(static (a, b) =>
        double.IsNaN(a) ? double.IsNaN(b) ? 0 : 1 : double.IsNaN(b) ? -1 : a.CompareTo(b));

    private static Projection Whole(Scan<Call> scan) => scan.Select(c => (c.Id, c.Bucket, c.Score, c.Rate, c.Name, c.Price, c.At, c.Late));

    private static async Task<List<Call>> ReadAsync(Projection projection) => await projection.As<Call>().ToRecordsAsync(Ct).ToListAsync(Ct);

    private async Task SameAsync<TKey>(
        VortexFile file, bool statistics, Func<Probe<Call>, Sym<TKey>> asked, Func<Call, TKey> key, IComparer<TKey> order, bool descending, int skip, int take,
        Func<Call, bool>? absent = null)
    {
        // The nulls last in either order, the ties in the order of the file.
        IOrderedEnumerable<Call> present = files.Calls.OrderBy(c => absent is not null && absent(c));
        Call[] expected = [.. (descending ? present.ThenByDescending(key, order) : present.ThenBy(key, order)).Skip(skip).Take(take)];
        Scan<Call> scan = file.Scan<Call>().With(new ScanOptions { UseStatistics = statistics });
        Assert.Equal(expected, await ReadAsync(Whole(descending ? scan.OrderByDescending(asked) : scan.OrderBy(asked)).Skip(skip).Take(take)));
    }

    /// <summary>One file of rows in no order but their time's, which climbs but for a late row in a thousand: ties, nulls and NaN in the other columns.</summary>
    public sealed class Files : IAsyncLifetime
    {
        private readonly string _directory = TestScratch.Create("vorticity-top-");

        internal string Path => System.IO.Path.Combine(_directory, "calls.vortex");

        internal Call[] Calls { get; } = Make();

        public async ValueTask InitializeAsync()
        {
            await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Call>(Path);
            await writer.WriteAsync<Call>(Calls, CancellationToken.None);
            await writer.CompleteAsync(CancellationToken.None);
        }

        public ValueTask DisposeAsync()
        {
            Directory.Delete(_directory, recursive: true);
            return ValueTask.CompletedTask;
        }

        private static Call[] Make()
        {
            Random random = new Random(29);
            DateTime start = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
            Call[] rows = new Call[Rows];
            for (int i = 0; i < rows.Length; i++)
            {
                // Scores of a few values, both infinities among them, NaN in the first rows alone.
                double score = random.Next(40) switch
                {
                    0 => double.PositiveInfinity,
                    1 => double.NegativeInfinity,
                    2 => i < Rows / 10 ? double.NaN : 0.5,
                    _ => random.Next(-3_000, 3_000) / 8.0,
                };
                rows[i] = new Call(
                    random.NextInt64(1_000_000_000),
                    random.Next(100),
                    score,
                    random.Next(5) == 0 ? null : random.Next(100) / 4f,
                    random.Next(6) == 0 ? null : $"https://example.org/name/{random.Next(20_000):D6}",
                    random.Next(-500_000, 500_000) / 100m,
                    start.AddSeconds((i / 3) - (random.Next(1_000) == 0 ? 90_000 : 0)),
                    random.Next(12) != 0 ? null : random.NextInt64(1_000));
            }

            return rows;
        }
    }
}
