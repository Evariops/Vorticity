using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// A group by of the rows a filter keeps folds them side by side, its columns gathered first, whether the filter keeps one
/// row in a hundred, which are gathered by their places, or nearly all, by their mask: the groups LINQ makes over the same
/// rows, nulls included, at every degree, by keys of each form; and rows chosen by their place in the file, which are left
/// where they lie.
/// </summary>
public sealed partial class GatheredRowsTests
{
    private const int Rows = 60_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1, 1)]
    [InlineData(10, 1)]
    [InlineData(50, 4)]
    [InlineData(99, 1)]
    [InlineData(99, 4)]
    public async Task TheRowsAFilterKeepsGroupAsTheyDoAlone(int percent, int degree)
    {
        Reading[] rows = Readings();
        string path = Path.Combine(Path.GetTempPath(), $"gathered-rows-{Guid.NewGuid():N}.vortex");
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using (VortexFileWriter writer = session.CreateWriter<Reading>(path))
            {
                await writer.WriteAsync<Reading>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            Reading[] kept = [.. rows.Where(r => r.Draw < percent)];
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Scan<Reading> Kept() => file.Scan<Reading>().Where(r => r.Draw < percent);

            // An integer, with nulls, and every kind of value beside it.
            List<ByCode> byCode = await Kept().GroupBy(r => r.Code)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Min(r => r.Value), g.Max(r => r.Price), g.CountDistinct(r => r.Name), g.Max(r => r.Name)))
                .As<ByCode>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(
                kept.GroupBy(r => r.Code)
                    .Select(g => new ByCode(g.Key, g.Count(), g.Sum(r => r.Value ?? 0), g.Min(r => r.Value), g.Max(r => r.Price), g.Select(r => r.Name).OfType<string>().Distinct().Count(), g.Select(r => r.Name).OfType<string>().Max(StringComparer.Ordinal)))
                    .OrderBy(g => g.Code ?? int.MinValue),
                byCode.OrderBy(g => g.Code ?? int.MinValue));

            // A text of few values, which the file keeps as a dictionary, with nulls; one of a value a row; and both an integer and a text.
            List<ByText> byName = await Kept().GroupBy(r => r.Name).Select(g => (g.Key, g.Count(), g.Sum(r => r.Price))).As<ByText>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(
                kept.GroupBy(r => r.Name).Select(g => new ByText(g.Key, g.Count(), g.Sum(r => r.Price))).OrderBy(g => g.Text, StringComparer.Ordinal),
                byName.OrderBy(g => g.Text, StringComparer.Ordinal));
            List<ByText> byId = await Kept().GroupBy(r => r.Id).Select(g => (g.Key, g.Count(), g.Sum(r => r.Price))).As<ByText>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(
                kept.GroupBy(r => r.Id).Select(g => new ByText(g.Key, g.Count(), g.Sum(r => r.Price))).OrderBy(g => g.Text, StringComparer.Ordinal),
                byId.OrderBy(g => g.Text, StringComparer.Ordinal));
            List<ByBoth> byBoth = await Kept().GroupBy(r => (r.Code, r.Name)).Select(g => (g.Key.Code, g.Key.Name, g.Count(), g.Sum(r => r.Value))).As<ByBoth>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(
                kept.GroupBy(r => (r.Code, r.Name)).Select(g => new ByBoth(g.Key.Code, g.Key.Name, g.Count(), g.Sum(r => r.Value ?? 0))).ToHashSet(),
                byBoth.ToHashSet());
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// A filter that keeps every row without its zones proving it, a text its rows all hold: the batches fold as they are,
    /// nothing gathered, into the groups of the rows with no filter.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ABatchWhoseEveryRowIsKeptGroupsAsItIs(int degree)
    {
        Reading[] rows = Readings();
        string path = Path.Combine(Path.GetTempPath(), $"gathered-rows-{Guid.NewGuid():N}.vortex");
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using (VortexFileWriter writer = session.CreateWriter<Reading>(path))
            {
                await writer.WriteAsync<Reading>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Scan<Reading> Kept() => file.Scan<Reading>().Where(r => r.Id.Contains("reading"));

            List<ByBoth> byCode = await Kept().GroupBy(r => r.Code).Select(g => (g.Key, g.Max(r => r.Name), g.Count(), g.Sum(r => r.Value))).As<ByBoth>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(
                rows.GroupBy(r => r.Code)
                    .Select(g => new ByBoth(g.Key, g.Select(r => r.Name).OfType<string>().Max(StringComparer.Ordinal), g.Count(), g.Sum(r => r.Value ?? 0)))
                    .OrderBy(g => g.Code ?? int.MinValue),
                byCode.OrderBy(g => g.Code ?? int.MinValue));
            List<ByText> byName = await Kept().GroupBy(r => r.Name).Select(g => (g.Key, g.Count(), g.Sum(r => r.Price))).As<ByText>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(
                rows.GroupBy(r => r.Name).Select(g => new ByText(g.Key, g.Count(), g.Sum(r => r.Price))).OrderBy(g => g.Text, StringComparer.Ordinal),
                byName.OrderBy(g => g.Text, StringComparer.Ordinal));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // Prices in quarters, whose sums are exact in every order.
    private static Reading[] Readings()
    {
        Random random = new Random(41);
        Reading[] rows = new Reading[Rows];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new Reading(
                random.Next(100),
                random.Next(11) == 0 ? null : random.Next(-300, 900),
                random.Next(7) == 0 ? null : $"station {random.Next(40)}",
                $"reading {random.Next(20_000):D8}",
                random.Next(5) == 0 ? null : random.NextInt64(-1_000_000, 1_000_000),
                random.Next(4_000) / 4.0);
        }

        return rows;
    }

    [VortexRecord]
    public partial record struct Reading(int Draw, int? Code, string? Name, string Id, long? Value, double Price);

    [VortexRecord]
    public partial record struct ByCode(int? Code, long Count, long Sum, long? Least, double Highest, long Names, string? LastName);

    [VortexRecord]
    public partial record struct ByText(string? Text, long Count, double Sum);

    [VortexRecord]
    public partial record struct ByBoth(int? Code, string? Name, long Count, long Sum);
}
