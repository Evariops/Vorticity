// A filter judged in two steps: its conditions on light columns, then those on a heavy text where a row is left. The answers
// are those of the rows added up here, whatever the order the conditions are written in, their nulls, and what each leaves.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Expressions;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Scan;

public sealed partial class FilterStepsTests : IAsyncLifetime
{
    private const int Rows = 50_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"vorticity-steps-{Guid.NewGuid():N}.vortex");
    private readonly List<Visit> _visits = [.. Enumerable.Range(0, Rows).Select(Made)];

    [VortexRecord]
    public readonly partial record struct Visit(int Number, int? Maybe, string Kind, string? Url);

    private static Visit Made(int row)
    {
        uint mixed = (uint)row * 2_654_435_761;
        return new Visit(
            (int)(mixed % 5_000), mixed % 7 == 0 ? null : (int)(mixed % 11), mixed % 3 == 0 ? "view" : "click",
            mixed % 13 == 0 ? null : string.Create(CultureInfo.InvariantCulture, $"/{mixed % 90}/{mixed:x8}/{row * 7_919L % 100_003:x5}/page"));
    }

    public async ValueTask InitializeAsync()
    {
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Visit>(_path);
        await writer.WriteAsync<Visit>(_visits.ToArray(), Ct);
        await writer.CompleteAsync(Ct);
    }

    public ValueTask DisposeAsync()
    {
        System.IO.File.Delete(_path);
        return ValueTask.CompletedTask;
    }

    public static TheoryData<string> Names => [.. Filters.Keys];

    // A comparison with a null is neither true nor false, and keeps no row. From one that leaves no row of most splits to ones that leave them all; the text first, last, twice, or under an Or.
    private static readonly Dictionary<string, (Func<Probe<Visit>, Predicate> Asked, Func<Visit, bool> Holds)> Filters = new Dictionary<string, (Func<Probe<Visit>, Predicate>, Func<Visit, bool>)>(StringComparer.Ordinal)
    {
        ["rare"] = (v => v.Number == 4_321 && v.Url.Contains("a"), v => v.Number == 4_321 && v.Url?.Contains("a", StringComparison.Ordinal) == true),
        ["text first"] = (v => v.Url.Contains("a") && v.Number == 4_321, v => v.Url?.Contains("a", StringComparison.Ordinal) == true && v.Number == 4_321),
        ["none"] = (v => v.Number == 6_000 && v.Url.Contains("a"), v => v.Number == 6_000 && v.Url?.Contains("a", StringComparison.Ordinal) == true),
        ["most"] = (v => v.Number < 4_900 && v.Url.StartsWith("/1"), v => v.Number < 4_900 && v.Url?.StartsWith("/1", StringComparison.Ordinal) == true),
        ["nulls"] = (v => v.Maybe == 3 && v.Url != null, v => v.Maybe == 3 && v.Url != null),
        ["null text"] = (v => v.Maybe != 3 && v.Url == null, v => v.Maybe is not null and not 3 && v.Url == null),
        ["light text"] = (v => v.Kind == "view" && v.Number < 40 && v.Url.Contains("7/page"), v => v.Kind == "view" && v.Number < 40 && v.Url?.Contains("7/page", StringComparison.Ordinal) == true),
        ["two of the text"] = (v => v.Url.StartsWith("/4") && v.Number < 100 && v.Url.Contains("b"), v => v.Url?.StartsWith("/4", StringComparison.Ordinal) == true && v.Number < 100 && v.Url?.Contains("b", StringComparison.Ordinal) == true),
        ["or"] = (v => v.Number < 100 && (v.Url.StartsWith("/4") || v.Maybe == 2), v => v.Number < 100 && (v.Url?.StartsWith("/4", StringComparison.Ordinal) == true || v.Maybe == 2)),
    };

    [Theory]
    [MemberData(nameof(Names))]
    public async Task TheAnswerIsThatOfTheRows(string name)
    {
        (Func<Probe<Visit>, Predicate> filter, Func<Visit, bool> holds) = Filters[name];
        List<Visit> expected = [.. _visits.Where(holds)];
        foreach (int degree in (int[])[1, 4])
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(_path, cancellationToken: Ct);
            Assert.Equal(expected.Count, await file.Scan<Visit>().Where(filter).CountAsync(Ct));
            Assert.Equal(expected, await file.Scan<Visit>().Where(filter).ToRecordsAsync(Ct).ToListAsync(Ct));
            Assert.Equal(expected.Sum(static v => (long)v.Number), await file.Scan<Visit>().Where(filter).SumAsync(v => v.Number, Ct));
            Dictionary<string, long> kinds = expected.GroupBy(static v => v.Kind).ToDictionary(static g => g.Key, static g => g.LongCount());
            Assert.Equal(kinds, await file.Scan<Visit>().Where(filter).GroupBy(v => v.Kind).Select(g => (g.Key, g.Count())).As<ByKind>().ToRecordsAsync(Ct).ToDictionaryAsync(static k => k.Kind, static k => k.Count, cancellationToken: Ct));
        }
    }

    [VortexRecord]
    public readonly partial record struct ByKind(string Kind, long Count);

    [Fact]
    public async Task TheTextIsReadLastAndTheLightColumnsFirst()
    {
        await using VortexFile file = await VortexSession.Default.OpenAsync(_path, cancellationToken: Ct);
        FilterSteps steps = FilterSteps.For(Expr.Contains(Expr.Field("Url"), FilterLiteral.From("a")) & Expr.Eq(Expr.Field("Number"), Expr.Literal(FilterLiteral.From(4_321))) & Expr.Eq(Expr.Field("Kind"), Expr.Literal(FilterLiteral.From("view"))), file.LayoutTree)!;
        Assert.Equal([0, 2], Enumerable.Range(0, 4).Where(field => steps.FirstColumns.Includes(field)));
        Assert.Equal([3], Enumerable.Range(0, 4).Where(field => steps.RestColumns.Includes(field)));
        Assert.Null(FilterSteps.For(Expr.Eq(Expr.Field("Number"), Expr.Literal(FilterLiteral.From(1))) & Expr.Eq(Expr.Field("Maybe"), Expr.Literal(FilterLiteral.From(2))), file.LayoutTree));
        Assert.Null(FilterSteps.For(Expr.Contains(Expr.Field("Url"), FilterLiteral.From("a")), file.LayoutTree));
        Assert.Null(FilterSteps.For(Expr.Eq(Expr.Field("Number"), Expr.Literal(FilterLiteral.From(1))) | Expr.Contains(Expr.Field("Url"), FilterLiteral.From("a")), file.LayoutTree));
    }
}
