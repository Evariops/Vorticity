// What the ranks of several keys read over round trips: read together, a window of keys at a time, over a sorted column and
// over a column's sorted runs, their fence pages first; and the slices of a filter, against the rows counted one by one,
// whatever a window holds and however little the file's index cache keeps.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.File;
using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Keys;
using Vorticity.Scanning;
using Vorticity.Serialization.Schemas;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Keys;

public sealed partial class KeysReadTogetherTests
{
    private const int Rows = 24_000;

    /// <summary>Rows a zone, each a chunk of its own.</summary>
    private const int Block = 256;

    /// <summary>
    /// Four sorted columns, whose keys come once, fill several zones each, are texts held by a few rows, and are floats
    /// through both zeros; and two unsorted ones, indexed, one of which holds nulls.
    /// </summary>
    [VortexRecord]
    public partial record struct Row(long Id, int Day, string Name, double Level, int Code, string? Tag);

    private static Row RowOf(int i) => new Row(
        1_000 + (10L * i) + (i * 7_919L % 7),
        i / 700,
        string.Create(CultureInfo.InvariantCulture, $"n{i / 5:D6}"),
        i < 11_000 ? (i - 11_000) / 8.0 : i < 11_600 ? -0.0 : i < 12_300 ? 0.0 : (i - 12_299) / 8.0,
        (int)((i * 7919L) % 5_003),
        i % 11 == 0 ? null : string.Create(CultureInfo.InvariantCulture, $"t{(i * 31) % 997:D4}"));

    /// <summary>Every run's fences in the index directory.</summary>
    private static FenceShape Inline => new FenceShape(InlineFences: int.MaxValue, PageBytes: 64 << 10);

    private static readonly Row[] All = [.. Enumerable.Range(0, Rows).Select(RowOf)];

    /// <summary>The filters of the columns, each with the rows it keeps.</summary>
    public static TheoryData<string> Columns => [nameof(Row.Id), nameof(Row.Day), nameof(Row.Name), nameof(Row.Level), nameof(Row.Code), nameof(Row.Tag)];

    [Theory]
    [MemberData(nameof(Columns))]
    public async Task TheSlicesOfAFilterAreItsRowsWhateverAWindowHolds(string column)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        bool indexed = column is nameof(Row.Code) or nameof(Row.Tag);
        foreach (FenceShape fences in indexed ? [Inline, new FenceShape(InlineFences: 2, PageBytes: 512)] : (FenceShape[])[Inline])
        {
            foreach (long kept in indexed ? [0L, VortexReadOptions.DefaultIndexCacheBytes] : (long[])[0L])
            {
                await using VortexFile file = await OpenAsync(await PathAsync(fences, indexed), kept, rounds: null);
                foreach (long budget in (long[])[1, 3_000, 40_000, KeySource.PreparedBytes])
                {
                    foreach ((VortexExpr filter, Func<Row, bool> keeps) in Filters(column))
                    {
                        (KeySource? source, _) = await KeyCursorBuilder.OpenSourceAsync(file, column, indexes: true, ct);
                        await using KeySource opened = Assert.IsAssignableFrom<KeySource>(source);
                        Assert.True(opened.Prepares);
                        List<(long Low, long High)> slices = await ExactCover.RangeAsync(filter, opened, column, ct, budget);
                        Assert.Equal(All.LongCount(keeps), slices.Sum(slice => slice.High - slice.Low));
                        List<long> rows = [];
                        foreach ((long low, long high) in slices)
                        {
                            Assert.True(await opened.SeekRankAsync(low, ct));
                            for (long rank = low; rank < high; rank++)
                            {
                                rows.Add(opened.Row);
                                Assert.True(rank + 1 == high || await opened.NextAsync(ct));
                            }
                        }

                        rows.Sort();
                        Assert.Equal(Enumerable.Range(0, Rows).Where(i => keeps(All[i])).Select(i => (long)i), rows);
                    }
                }
            }
        }
    }

    [Fact]
    public async Task AScanInKeyOrderKeepsTheRowsOfItsFilter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using VortexFile file = await OpenAsync(await PathAsync(FenceShape.Default, appended: true), 0, rounds: null);
        long[] ids = [.. Enumerable.Range(0, 90).Select(i => All[i * 266].Id)];
        int[] codes = [.. Enumerable.Range(0, 70).Select(i => i * 73)];
        List<Row> found = await file.Scan<Row>().Where(r => r.Id.In(ids) & r.Day < 30 & r.Id > 20_000).OrderBy(r => r.Id).ToRecordsAsync(ct).ToListAsync(ct);
        Assert.Equal(All.Where(r => ids.Contains(r.Id) && r.Day < 30 && r.Id > 20_000), found);
        found = await file.Scan<Row>().Where(r => r.Code.In(codes) & r.Code < 4_000 & r.Day != 3).OrderByDescending(r => r.Code).ToRecordsAsync(ct).ToListAsync(ct);
        Assert.Equal(
            All.Select((r, i) => (Row: r, At: i)).Where(e => codes.Contains(e.Row.Code) && e.Row.Code < 4_000 && e.Row.Day != 3)
                .OrderByDescending(e => e.Row.Code).ThenByDescending(e => e.At).Select(e => e.Row),
            found);
    }

    [Fact]
    public async Task AListOverASortedColumnReadsItsZonesInOneRound()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using Rounds<int> rounds = new Rounds<int>();
        await using VortexFile file = await OpenAsync(await PathAsync(FenceShape.Default, appended: false), 0, rounds);
        long[] ids = [.. Enumerable.Range(0, 40).Select(i => All[i * 499].Id)];
        long expected = All.LongCount(r => ids.Contains(r.Id));

        // The forty zones, their map read with the file's tail.
        Assert.Equal(expected, await rounds.RoundsAsync(() => file.Scan<Row>().Where(r => r.Id.In(ids)).CountAsync(ct).AsTask(), [1], ct));

        // A key between two zones, which their bounds place, then one of the second's own.
        ids = [.. Enumerable.Range(3, 20).SelectMany(zone => (long[])[All[zone * 2 * Block].Id - 1, All[(zone * 2 * Block) + 9].Id])];
        Assert.Equal(20, await rounds.RoundsAsync(() => file.Scan<Row>().Where(r => r.Id.In(ids)).CountAsync(ct).AsTask(), [1], ct));

        // A range's two ends, whichever is written first.
        Assert.Equal(
            All.LongCount(r => r.Id > 45_678 && r.Id <= 130_010),
            await rounds.RoundsAsync(() => file.Scan<Row>().Where(r => r.Id > 45_678 & r.Id <= 130_010).CountAsync(ct).AsTask(), [1], ct));
        Assert.Equal(
            All.LongCount(r => r.Id > 45_678 && r.Id <= 130_010),
            await rounds.RoundsAsync(() => file.Scan<Row>().Where(r => r.Id <= 130_010 & r.Id > 45_678).CountAsync(ct).AsTask(), [1], ct));

        // A key whose rows fill several zones: the zone they begin in and the one they end in.
        Assert.Equal(700, await rounds.RoundsAsync(() => file.Scan<Row>().Where(r => r.Day == 12).CountAsync(ct).AsTask(), [1], ct));

        // Past the column's ends the zone map tells the count.
        Assert.Equal(0, await rounds.RoundsAsync(() => file.Scan<Row>().Where(r => r.Id.In(1L, 2L, 3L)).CountAsync(ct).AsTask(), [], ct));
    }

    [Fact]
    public async Task AListOverSortedRunsReadsItsSegmentsInOneRound()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using Rounds<int> rounds = new Rounds<int>();
        await using VortexFile file = await OpenAsync(await PathAsync(Inline, appended: true), 0, rounds);
        int[] codes = [.. Enumerable.Range(0, 30).Select(i => 5 + (i * 160))];
        long expected = All.LongCount(r => codes.Contains(r.Code));
        Assert.Equal(expected, await rounds.RoundsAsync(() => file.Scan<Row>().Where(r => r.Code.In(codes)).CountAsync(ct).AsTask(), [1], ct));

        // Texts whose entries begin in one segment and end in the next, and texts no row holds, between two that are.
        string[] tags = [.. Enumerable.Range(0, 60).Select(i => string.Create(CultureInfo.InvariantCulture, $"t{i * 16:D4}{(i % 3 == 0 ? "x" : "")}"))];
        Assert.Equal(
            All.LongCount(r => tags.Contains(r.Tag)),
            await rounds.RoundsAsync(() => file.Scan<Row>().Where(r => r.Tag.In(tags)).CountAsync(ct).AsTask(), [1], ct));

        // Runs whose fences lie in pages read a page each before, together.
        await using VortexFile paged = await OpenAsync(await PathAsync(FenceShape.Default, appended: true), 0, rounds);
        Assert.Equal(expected, await rounds.RoundsAsync(() => paged.Scan<Row>().Where(r => r.Code.In(codes)).CountAsync(ct).AsTask(), [2, 1], ct));
    }

    [Fact]
    public async Task ACursorPutsItsRunsAtTheirEntriesInOneRound()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using Rounds<int> rounds = new Rounds<int>();
        await using VortexFile file = await OpenAsync(await PathAsync(Inline, appended: true), 0, rounds);
        await using KeyCursor cursor = await file.Keys(nameof(Row.Code)).WithSource(KeySourceKind.SortedRuns).OpenAsync(ct);
        (int Code, long Row)[] oracle = [.. All.Select((r, i) => (r.Code, (long)i)).Order()];

        Assert.Equal(4, (await file.Keys(nameof(Row.Code)).WithSource(KeySourceKind.SortedRuns).ExplainAsync(ct)).Runs);
        Assert.True(await rounds.RoundsAsync(() => cursor.SeekFirstAsync(ct).AsTask(), [4], ct));
        Assert.Equal(oracle[0], (cursor.Key.SignedValue, cursor.Row));
        Assert.True(await rounds.RoundsAsync(() => cursor.SeekLastAsync(ct).AsTask(), [4], ct));
        Assert.Equal(oracle[^1], (cursor.Key.SignedValue, cursor.Row));

        // At a rank, each run where the rank would fall in it, which over runs that interleave is its segment or the one
        // beside it.
        foreach ((int rank, int[] sizes) in ((int, int[])[])[(17_000, [4]), (5_000, [4]), (9_000, [4, 1])])
        {
            await using KeyCursor ranked = await file.Keys(nameof(Row.Code)).WithSource(KeySourceKind.SortedRuns).OpenAsync(ct);
            Assert.True(await rounds.RoundsAsync(() => ranked.SeekRankAsync(rank, ct).AsTask(), sizes, ct));
            Assert.Equal(oracle[rank], (ranked.Key.SignedValue, ranked.Row));
        }
    }

    // ------------------------------------------------------------------------------ the filters

    private static IEnumerable<(VortexExpr Filter, Func<Row, bool> Keeps)> Filters(string column)
    {
        ColumnFieldExpr field = Expr.Field(column);
        Func<Row, IComparable?> value = ValueOf(column);
        Random random = new Random(41);
        IComparable[] held = [.. All.Select(value).OfType<IComparable>()];
        IComparable Drawn() => random.Next(8) switch
        {
            // Past either end, between two keys, or a key held.
            0 => held[0] switch { long => (IComparable)(-5L), double => -1e9, _ => "a" },
            1 => held[0] switch { long => (IComparable)9_999_999L, double => 1e9, _ => "zz" },
            2 => held[random.Next(held.Length)] switch { long l => (IComparable)(l + 3), double d => d + 0.01, IComparable s => s + "x" },
            _ => held[random.Next(held.Length)],
        };

        foreach (int count in (int[])[1, 2, 9, 60, 700])
        {
            IComparable[] keys = [.. Enumerable.Range(0, count).Select(_ => Drawn())];
            yield return (Expr.In(field, [.. keys.Select(Of)]), r => value(r) is { } v && keys.Any(k => Same(v, k)));
        }

        for (int i = 0; i < 6; i++)
        {
            IComparable a = Drawn();
            IComparable b = Drawn();
            IComparable c = Drawn();
            VortexExpr after = Compared(field, ComparisonOp.Greater, a);
            VortexExpr upTo = Compared(field, ComparisonOp.LessOrEqual, b);
            yield return (Expr.And(after, upTo), r => value(r) is { } v && Sign(v, a) > 0 && Sign(v, b) <= 0);
            yield return (Expr.And(upTo, after), r => value(r) is { } v && Sign(v, a) > 0 && Sign(v, b) <= 0);
            yield return (
                Expr.Or(Compared(field, ComparisonOp.Less, a), Expr.Or(Compared(field, ComparisonOp.Equal, b), Compared(field, ComparisonOp.GreaterOrEqual, c))),
                r => value(r) is { } v && (Sign(v, a) < 0 || Sign(v, b) == 0 || Sign(v, c) >= 0));
            yield return (
                Expr.And(Expr.In(field, Of(c), Of(a), Of(b)), Compared(field, ComparisonOp.LessOrEqual, b)),
                r => value(r) is { } v && (Sign(v, a) == 0 || Sign(v, b) == 0 || Sign(v, c) == 0) && Sign(v, b) <= 0);
        }

        if (held[0] is string)
        {
            foreach (string prefix in (string[])["n00", "n0012", "t0", "t09", "q"])
            {
                yield return (Expr.StartsWith(field, FilterLiteral.From(prefix)), r => value(r) is string v && v.StartsWith(prefix, StringComparison.Ordinal));
            }
        }
    }

    private static Func<Row, IComparable?> ValueOf(string column) => column switch
    {
        nameof(Row.Id) => r => r.Id,
        nameof(Row.Day) => r => (long)r.Day,
        nameof(Row.Name) => r => r.Name,
        nameof(Row.Level) => r => r.Level,
        nameof(Row.Code) => r => (long)r.Code,
        _ => r => r.Tag,
    };

    private static int Sign(IComparable left, IComparable right) => left is string text
        ? Math.Sign(string.CompareOrdinal(text, (string)right))
        : left is double number ? (number < (double)right ? -1 : number > (double)right ? 1 : 0) : left.CompareTo(right);

    private static bool Same(IComparable left, IComparable right) => Sign(left, right) == 0;

    private static FilterLiteral Of(IComparable key) => key switch
    {
        long l => FilterLiteral.From(l),
        double d => FilterLiteral.From(d),
        _ => FilterLiteral.From((string)key),
    };

    private static VortexExpr Compared(FieldExpr field, ComparisonOp op, IComparable key) => new ComparisonExpr(field, op, Of(key));

    // ------------------------------------------------------------------------------ the file

    /// <summary>
    /// The rows, written at once, which states the texts sorted too, or <paramref name="appended"/> twice, in three runs of
    /// the indexed columns.
    /// </summary>
    private static Task<string> PathAsync(FenceShape fences, bool appended) =>
        SharedFiles.GetAsync($"{nameof(KeysReadTogetherTests)}/{fences}/{appended}", async path =>
        {
            VortexWriteOptions options = new VortexWriteOptions
            {
                RowBlockSize = Block,
                DataBlockTargetBytes = 1,
                IndexBudgetPerMille = 1_000_000,
                Fences = fences,
                WritePolicy = WritePolicy.None
                    .For(nameof(Row.Code), IndexSpec.SortedRuns.WithSegmentEntries(64))
                    .For(nameof(Row.Tag), IndexSpec.SortedRuns.WithSegmentEntries(64)),
            };
            int start = 0;
            foreach (int count in appended ? [40 * Block, 30 * Block, Rows - (70 * Block)] : (int[])[Rows])
            {
                await using VortexFileWriter writer = start == 0
                    ? VortexSession.Default.CreateWriter<Row>(path, options)
                    : await VortexFileWriter.AppendAsync(path, options, CancellationToken.None);
                await writer.WriteAsync<Row>(All.AsSpan(start, count), CancellationToken.None);
                await writer.CompleteAsync(CancellationToken.None);
                start += count;
            }
        });

    /// <summary>The file over a source whose every read is a round trip, held in <paramref name="rounds"/>, its index directory read.</summary>
    private static async Task<VortexFile> OpenAsync(string path, long indexCache, Rounds<int>? rounds, bool verify = false)
    {
        VortexFile file = await VortexFile.OpenAsync(
            new RoundTrips(MemoryMappedSegmentSource.Open(path), rounds),
            new VortexOpenOptions { IndexCacheBytes = indexCache, VerifyStatistics = verify },
            CancellationToken.None);
        await file.ReadIndexDirectoryAsync(CancellationToken.None);
        return file;
    }

    /// <summary>A source that copies nothing and is read as one over a network: each of its reads a round trip, of as many segments.</summary>
    private sealed class RoundTrips(ISegmentReader inner, Rounds<int>? rounds) : ISegmentReader
    {
        public ValueTask<long> GetLengthAsync(CancellationToken cancellationToken) => inner.GetLengthAsync(cancellationToken);

        public async ValueTask<SegmentOwner> ReadAsync(SegmentSpec spec, CancellationToken cancellationToken)
        {
            await HeldAsync(1, cancellationToken);
            return await inner.ReadAsync(spec, cancellationToken);
        }

        public async ValueTask ReadManyAsync(SegmentRequestSet requests, CancellationToken cancellationToken)
        {
            await HeldAsync(requests.Count, cancellationToken);
            await inner.ReadManyAsync(requests, cancellationToken);
        }

        public async ValueTask<SegmentOwner> ReadRangeAsync(long offset, int length, int alignment, CancellationToken cancellationToken)
        {
            await HeldAsync(1, cancellationToken);
            return await inner.ReadRangeAsync(offset, length, alignment, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        private Task HeldAsync(int segments, CancellationToken cancellationToken) =>
            rounds?.HoldAsync(segments, cancellationToken) ?? Task.CompletedTask;
    }
}
