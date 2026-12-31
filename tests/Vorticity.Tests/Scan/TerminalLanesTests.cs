// A count and an existence over many windows of one file, on one lane and on several: the lanes take a
// window's splits each and finish them out of order, so every answer is held against one computed from
// the rows themselves, under a range and a take too; and an extreme under a filter on another column,
// which the column's zone bounds now order and cut short, against the rows.
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.IO;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Scan;

public sealed partial class TerminalLanesTests
{
    /// <summary>A row of two texts of few values and a measure.</summary>
    [VortexRecord]
    public partial record struct Place(string City, string? Region, int Measure);

    /// <summary>Rows of the file: three windows of a chunk and a part of a fourth.</summary>
    private const int Rows = 400_000;

    [Fact]
    public async Task EveryDegreeCountsWhatTheRowsSay()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (byte[] bytes, long[] keys, double[] measures) = await WriteAsync();
        await using VortexFile file = await MemoryFiles.OpenAsync(bytes);
        VortexExpr low = Expr.Lt(Expr.Field("measure"), Expr.Literal(FilterLiteral.From(0.5)));
        VortexExpr none = Expr.And(
            Expr.Gt(Expr.Field("measure"), Expr.Literal(FilterLiteral.From(0.25))),
            Expr.Lt(Expr.Field("measure"), Expr.Literal(FilterLiteral.From(0.25 + 1e-12))));
        VortexExpr rare = Expr.Gt(Expr.Field("measure"), Expr.Literal(FilterLiteral.From(0.99999)));
        long[] taken = [.. Enumerable.Range(0, 5_000).Select(i => (long)i * 79)];
        RowRange range = RowRange.FromLength(70_000, 250_000);

        foreach (int degree in (int[])[1, 2, 4, 8])
        {
            ScanBuilder Scan(VortexExpr filter) => file.ScanBuilder().Where(filter).WithDegreeOfParallelism(degree);

            Assert.Equal(measures.Count(m => m < 0.5), await Scan(low).CountAsync(ct));
            Assert.Equal(measures.Count(m => m > 0.99999), await Scan(rare).CountAsync(ct));
            Assert.Equal(0, await Scan(none).CountAsync(ct));
            Assert.True(await Scan(low).AnyAsync(ct));
            Assert.Equal(measures.Any(m => m > 0.99999), await Scan(rare).AnyAsync(ct));
            Assert.False(await Scan(none).AnyAsync(ct));

            Assert.Equal(
                Enumerable.Range((int)range.Start, (int)range.Length).Count(i => measures[i] < 0.5),
                await Scan(low).Rows(range).CountAsync(ct));
            Assert.Equal(taken.Count(i => measures[i] < 0.5), await Scan(low).Take(taken).CountAsync(ct));

            Assert.Equal(
                keys.Where((_, i) => measures[i] < 0.5).Max(),
                (await Scan(low).MaxAsync("key", ct)).SignedValue);
            Assert.Equal(
                keys.Where((_, i) => measures[i] < 0.5).Min(),
                (await Scan(low).MinAsync("key", ct)).SignedValue);
            Assert.Equal(FilterLiteralKind.Null, (await Scan(none).MaxAsync("key", ct)).Kind);
        }
    }

    [Fact]
    public async Task ACancelledCountOnLanesThrows()
    {
        (byte[] bytes, _, _) = await WriteAsync();
        await using VortexFile file = await MemoryFiles.OpenAsync(bytes);
        using CancellationTokenSource cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        VortexExpr low = Expr.Lt(Expr.Field("measure"), Expr.Literal(FilterLiteral.From(0.5)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await file.ScanBuilder().Where(low).WithDegreeOfParallelism(4).CountAsync(cancelled.Token));
    }

    /// <summary>
    /// A count of two conditions over columns of a dictionary, which no one encoding answers, judges each column's distinct
    /// values and reads its codes: it never holds the sixteen bytes a row its texts take put back in their rows, on one lane
    /// or on several, and an extreme under the same conditions is the rows'.
    /// </summary>
    [Fact]
    public async Task ACountOverDictionariesNeverPutsTheirTextsBackInTheirRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Random random = new Random(144);
        Place[] rows = new Place[Rows];
        for (int row = 0; row < Rows; row++)
        {
            int region = random.Next(9);
            rows[row] = new Place($"a city whose name is long enough {random.Next(300):D3}", region == 8 ? null : $"a region of the country {region}", random.Next());
        }

        string path = Path.Combine(Path.GetTempPath(), $"vorticity-terminal-{Guid.NewGuid():N}.vortex");
        try
        {
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Place>(path))
            {
                await writer.WriteAsync<Place>(rows, ct);
                await writer.CompleteAsync(ct);
            }

            await using VortexFile file = await HostProcess.OpenMappedAsync(VortexSession.Default, path, ct);
            string city = rows[7].City;
            string region = rows.First(r => r.Region is not null).Region!;
            VortexExpr both = Expr.And(
                Expr.Eq(Expr.Field("City"), Expr.Literal(FilterLiteral.From(city))),
                Expr.Ne(Expr.Field("Region"), Expr.Literal(FilterLiteral.From(region))));
            Place[] kept = [.. rows.Where(r => r.City == city && r.Region is not null && r.Region != region)];
            Assert.NotEmpty(kept);
            foreach (int degree in (int[])[1, 4])
            {
                QueryMemoryBudget budget = Budgets.Of(256L << 20, process: null);
                using Work question = budget.Engine.Begin(budget.Ceiling);
                Assert.Equal(kept.Length, await file.ScanBuilder().Where(both).WithDegreeOfParallelism(degree).WithWork(question).CountAsync(ct));

                // The codes and the dictionaries of a chunk are 430 KB; the views of its texts beside them, 1.2 MB. A mebibyte
                // is what the pages of the lane's room come to for them.
                Assert.True(degree > 1 || question.Peak <= 1 << 20, $"{question.Peak} bytes at once on one lane");
                Assert.Equal(kept.Max(r => r.Measure), (await file.ScanBuilder().Where(both).WithDegreeOfParallelism(degree).MaxAsync("Measure", ct)).SignedValue);
                Assert.Equal(
                    FilterLiteral.From(kept.Select(r => r.Region!).Min(StringComparer.Ordinal)!),
                    await file.ScanBuilder().Where(both).WithDegreeOfParallelism(degree).MinAsync("Region", ct));
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>A file of rising keys and pseudo-random measures, and its columns.</summary>
    private static async Task<(byte[] Bytes, long[] Keys, double[] Measures)> WriteAsync()
    {
        DTypeArena types = new DTypeArena();
        CanonicalArena arena = new CanonicalArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType f64 = types.Primitive(PType.F64, Nullability.NonNullable);
        DType schema = types.Struct(["key", "measure"], [i64, f64], Nullability.NonNullable);
        VortexBuffer keyBuffer = arena.Allocate(Rows * sizeof(long), sizeof(long), out Span<byte> keyBytes);
        VortexBuffer measureBuffer = arena.Allocate(Rows * sizeof(double), sizeof(double), out Span<byte> measureBytes);
        Span<long> keyValues = MemoryMarshal.Cast<byte, long>(keyBytes);
        Span<double> measureValues = MemoryMarshal.Cast<byte, double>(measureBytes);
        Random random = new Random(0x1A9E5);
        for (int row = 0; row < Rows; row++)
        {
            keyValues[row] = row * 3L;
            measureValues[row] = random.NextDouble();
        }

        long[] keys = keyValues.ToArray();
        double[] measures = measureValues.ToArray();
        int key = arena.AddPrimitive(i64, Rows, Validity.NonNullable, PType.I64, keyBuffer);
        int measure = arena.AddPrimitive(f64, Rows, Validity.NonNullable, PType.F64, measureBuffer);
        int root = arena.AddStruct(schema, Rows, Validity.NonNullable, [key, measure]);
        using MemoryStream stream = new MemoryStream();
        await using (VortexFileWriter writer = VortexFileWriter.Create(new StreamSegmentSink(stream, ownsStream: false), schema, new VortexWriteOptions()))
        {
            using RecordBatch batch = new RecordBatch(arena, root, 0);
            await writer.WriteAsync(batch);
            await writer.CompleteAsync();
        }

        return (stream.ToArray(), keys, measures);
    }
}
