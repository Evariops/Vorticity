using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Parquet;
using Xunit;

namespace Vorticity.Tests.Scan;

/// <summary>The first rows of each value of a key (<see cref="Scan{TRecord}.TakeBy{TKey}"/>), against the same rows chosen in memory.</summary>
public sealed partial class FirstRowsTests
{
    private const int Count = 120_000;

    private static readonly Lazy<Event[]> s_rows = new Lazy<Event[]>(Rows);

    private static readonly Lazy<Task<(string Vortex, string Parquet)>> s_files = new Lazy<Task<(string, string)>>(WriteAsync);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The sources a scan reads: one read at places by lanes, one by row groups, a result read once.</summary>
    public enum Kind
    {
        Vortex,
        Parquet,
        Result,
    }

    public static TheoryData<Kind, int, long> Cases => new MatrixTheoryData<Kind, int, long>([Kind.Vortex, Kind.Parquet, Kind.Result], [1, 8], [1L << 30, 8L << 20]);

    /// <summary>A key of few values and one of many, with nulls, in the order of a column, of its reverse, and of the rows.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TheFirstRowsOfEachValueComeInTheOrderOfTheScan(Kind kind, int degree, long budget)
    {
        Event[] rows = s_rows.Value;
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MemoryBudget = Budgets.Of(budget);
        });
        await using Opened source = await Opened.OfAsync(kind, session);

        Assert.Equal(
            rows.OrderByDescending(e => e.Time).ThenBy(e => e.Id).GroupBy(e => e.Tenant).SelectMany(g => g.Take(3)).OrderByDescending(e => e.Time).ThenBy(e => e.Id),
            await ListAsync(source.Scan().OrderByDescending(e => e.Time).TakeBy(3, e => e.Tenant)));
        Assert.Equal(
            rows.GroupBy(e => e.Tenant).SelectMany(g => g.Take(2)).OrderBy(e => e.Id),
            await ListAsync(source.Scan().TakeBy(2, e => e.Tenant)));
        Assert.Equal(
            rows.OrderBy(e => e.Price).ThenBy(e => e.Id).GroupBy(e => e.User).SelectMany(g => g.Take(1)).OrderBy(e => e.Price).ThenBy(e => e.Id),
            await ListAsync(source.Scan().OrderBy(e => e.Price).TakeBy(1, e => e.User)));
    }

    /// <summary>A key of two columns, a filter before and one after, and what a question asks of the rows kept.</summary>
    [Theory]
    [InlineData(Kind.Vortex)]
    [InlineData(Kind.Parquet)]
    [InlineData(Kind.Result)]
    public async Task ItsRowsAreAScansLikeAnyOther(Kind kind)
    {
        Event[] rows = s_rows.Value;
        await using Opened source = await Opened.OfAsync(kind, VortexSession.Default);
        Event[] kept = [.. rows.Where(e => e.Time > 500).OrderBy(e => e.Time).ThenBy(e => e.Id).GroupBy(e => (e.Tenant, e.Kind)).SelectMany(g => g.Take(5)).OrderBy(e => e.Time).ThenBy(e => e.Id)];

        Assert.Equal(kept, await ListAsync(Asked()));
        Assert.Equal(kept.Length, await Asked().CountAsync(Ct));
        Assert.Equal(kept.Where(e => e.Kind == 2), await ListAsync(Asked().Where(e => e.Kind == 2)));
        Assert.Equal(kept.Skip(7).Take(11).Select(e => e.Id), await Asked().Select(e => e.Id).Skip(7).Take(11).ToListAsync(Ct));
        Assert.Equal(kept.Sum(e => (long)e.User), await Asked().SumAsync(e => e.User, Ct));

        Scan<Event> Asked() => source.Scan().Where(e => e.Time > 500).OrderBy(e => e.Time).TakeBy(5, e => (e.Tenant, e.Kind));
    }

    /// <summary>A key of a text beside numbers, a float and a boolean, a zero of either sign one value and NaN one, as a group by has them.</summary>
    [Fact]
    public async Task AKeyWithATextInItHasTheValuesOfAGroupBy()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-mixed-{Guid.NewGuid():N}.vortex");
        Random random = new Random(11);
        Mixed[] rows = [.. Enumerable.Range(0, 20_000).Select(id => new Mixed(
            id, random.Next(9) == 0 ? null : new string('x', random.Next(30)), random.Next(4) switch { 0 => 0.0, 1 => -0.0, 2 => double.NaN, _ => null }, random.Next(3) switch { 0 => true, 1 => false, _ => null }, random.Next(3) - 1L))];
        try
        {
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Mixed>(path))
            {
                await writer.WriteAsync<Mixed>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            List<long> kept = await file.Scan<Mixed>().TakeBy(1, e => (e.Text, e.Ratio, e.Flag, e.Number)).Select(e => e.Id).ToListAsync(Ct);
            Assert.Equal(rows.GroupBy(e => (e.Text, e.Ratio == 0 ? 0.0 : e.Ratio, e.Flag, e.Number)).Select(g => g.First().Id).Order(), kept);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>Four questions at once, of a key of few values and of one of many, under a budget that holds none of them whole: each answers.</summary>
    [Theory]
    [InlineData(1, 4L << 20)]
    [InlineData(4, 8L << 20)]
    public async Task QuestionsThatShareASmallBudgetAnswer(int degree, long budget)
    {
        QueryMemoryBudget memory = Budgets.Of(budget);
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MemoryBudget = memory;
        });
        await using Opened source = await Opened.OfAsync(Kind.Vortex, session);
        List<long>[] found = await Task.WhenAll(Enumerable.Range(0, 4).Select(async q =>
        {
            Scan<Event> scan = source.Scan().OrderByDescending(e => e.Time);
            return await (q % 2 == 0 ? scan.TakeBy(3, e => e.Tenant) : scan.TakeBy(1, e => (e.Tenant, e.User))).Select(e => e.Id).ToListAsync(Ct);
        }));

        IEnumerable<Event> ordered = s_rows.Value.OrderByDescending(e => e.Time).ThenBy(e => e.Id);
        long[] few = [.. ordered.GroupBy(e => e.Tenant).SelectMany(g => g.Take(3)).OrderByDescending(e => e.Time).ThenBy(e => e.Id).Select(e => e.Id)];
        long[] many = [.. ordered.GroupBy(e => (e.Tenant, e.User)).Select(g => g.First()).OrderByDescending(e => e.Time).ThenBy(e => e.Id).Select(e => e.Id)];
        for (int q = 0; q < found.Length; q++)
        {
            Assert.Equal(q % 2 == 0 ? few : many, found[q]);
        }

        Assert.InRange(memory.PeakBytes, 1, memory.CeilingBytes);
    }

    /// <summary>The other columns are read at the rows kept alone.</summary>
    [Fact]
    public async Task TheOtherColumnsAreReadWhereRowsAreKept()
    {
        await using Opened source = await Opened.OfAsync(Kind.Vortex, VortexSession.Default);
        Scan<Event> first = source.Scan().Where(e => e.Id < 40_000).TakeBy(1, e => e.Kind);
        Assert.Equal(4, (await ListAsync(first)).Count);
        Scan<Event> whole = source.Scan().Where(e => e.Id < 40_000);
        _ = await ListAsync(whole);
        Assert.True(first.Metrics.BytesRequested < whole.Metrics.BytesRequested, $"{first.Metrics.BytesRequested} bytes for four rows, {whole.Metrics.BytesRequested} for all");
    }

    /// <summary>A question that asks for one column of the rows kept reads no other but the key's and the order's.</summary>
    [Fact]
    public async Task OnlyTheColumnsAskedForAreRead()
    {
        await using Opened source = await Opened.OfAsync(Kind.Vortex, VortexSession.Default);
        Event[] kept = [.. s_rows.Value.GroupBy(e => e.User).Select(g => g.First()).OrderBy(e => e.Id)];
        Scan<Event> whole = source.Scan().TakeBy(1, e => e.User);
        Assert.Equal(kept, await ListAsync(whole));
        Scan<Event> first = source.Scan().TakeBy(1, e => e.User);
        Assert.Equal(kept.Select(e => e.Price), await first.Select(e => e.Price).ToListAsync(Ct));
        Assert.True(first.Metrics.BytesRequested * 2 < whole.Metrics.BytesRequested, $"{first.Metrics.BytesRequested} bytes for a column, {whole.Metrics.BytesRequested} for all");
        Assert.Equal(kept.Length, await source.Scan().TakeBy(1, e => e.User).CountAsync(Ct));
        Assert.Equal(kept.Count(e => e.Kind == 1), await source.Scan().TakeBy(1, e => e.User).Where(e => e.Kind == 1).CountAsync(Ct));
    }

    [Fact]
    public async Task ACountOfNoRowIsRefused()
    {
        await using Opened source = await Opened.OfAsync(Kind.Vortex, VortexSession.Default);
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Scan().TakeBy(0, e => e.Tenant));
        Assert.Throws<ArgumentException>(() => source.Scan().TakeBy(1, e => (e.Tenant, 3)));
        Assert.Empty(await ListAsync(source.Scan().Where(e => e.Id < 0).TakeBy(1, e => e.Tenant)));
    }

    private static async Task<List<Event>> ListAsync(Scan<Event> scan)
    {
        List<Event> rows = [];
        await foreach (Event row in scan.ToRecordsAsync(Ct))
        {
            rows.Add(row);
        }

        return rows;
    }

    private static Event[] Rows()
    {
        Random random = new Random(7);
        return [.. Enumerable.Range(0, Count).Select(id => new Event(
            id, random.Next(50) is var t && t == 13 ? null : $"tenant {t}", random.Next(30_000), random.Next(10_000), random.Next(1_000) / 4.0, random.Next(4), $"message {random.Next()}"))];
    }

    private static async Task<(string Vortex, string Parquet)> WriteAsync()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-firsts-{Guid.NewGuid():N}");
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

        await using ParquetFileWriter parquet = VortexSession.Default.CreateParquetWriter<Event>(path + ".parquet", new ParquetWriteOptions { RowGroupRows = 32_768 });
        await parquet.WriteAsync<Event>(s_rows.Value, CancellationToken.None);
        await parquet.CompleteAsync(CancellationToken.None);
        return (path + ".vortex", path + ".parquet");
    }

    /// <summary>One of the sources, open.</summary>
    private sealed class Opened(Func<Scan<Event>> scan, IAsyncDisposable file) : IAsyncDisposable
    {
        internal static async Task<Opened> OfAsync(Kind kind, VortexSession session)
        {
            (string vortex, string parquet) = await s_files.Value;
            if (kind == Kind.Parquet)
            {
                ParquetFile rows = await ParquetFile.OpenAsync(parquet, ParquetOpenOptions.Default, session, Ct);
                return new Opened(() => rows.Scan<Event>(), rows);
            }

            VortexFile file = await session.OpenAsync(vortex, cancellationToken: Ct);
            return new Opened(
                kind == Kind.Vortex
                    ? () => file.Scan<Event>()
                    : () => file.Scan<Event>().Select(e => (e.Id, e.Tenant, e.User, e.Time, e.Price, e.Kind, e.Message)).As<Event>(),
                file);
        }

        internal Scan<Event> Scan() => scan();

        public ValueTask DisposeAsync() => file.DisposeAsync();
    }

    [VortexRecord]
    public partial record struct Mixed(long Id, string? Text, double? Ratio, bool? Flag, long Number);

    [VortexRecord]
    public partial record struct Event(long Id, string? Tenant, int User, int Time, double Price, int Kind, string Message);
}
