// The sum of a column in the file statistics: that of its valid values, exact, an integer's or a decimal's; none past 64 bits,
// nor of floats; and the one a file has once rows were appended to it, whether its last block was full or not.
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Writing;

public sealed partial class ColumnSumTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1, 1)]
    [InlineData(100_000, 1)]
    [InlineData(300_000, 4)]
    public async Task AFileStatesTheSumOfItsIntegersAndDecimals(int count, int degree)
    {
        string scratch = TestScratch.Create("vorticity-sums-");
        try
        {
            string path = Path.Combine(scratch, "rows.vortex");
            Row[] rows = Rows(count, seed: 3);
            await WriteAsync(path, rows, degree);
            await AssertSumsAsync(path, rows);
        }
        finally
        {
            Refusals.DeleteDirectory(scratch);
        }
    }

    /// <summary>The new rows' sum on top of the old statistic's, when the old rows end a block; none, rather than a wrong one, otherwise.</summary>
    [Theory]
    [InlineData(65_536)]
    [InlineData(70_001)]
    public async Task AnAppendKeepsTheSumOfEveryRow(int first)
    {
        string scratch = TestScratch.Create("vorticity-sums-");
        try
        {
            string path = Path.Combine(scratch, "rows.vortex");
            Row[] rows = Rows(first, seed: 5);
            await WriteAsync(path, rows, degree: 1);
            Row[] more = Rows(20_000, seed: 7);
            await using (VortexFileWriter writer = await VortexFileWriter.AppendAsync(path, cancellationToken: Ct))
            {
                await writer.WriteAsync<Row>(more, Ct);
                await writer.CompleteAsync(Ct);
            }

            await AssertSumsAsync(path, [.. rows, .. more], isStated: first % 8_192 == 0);
        }
        finally
        {
            Refusals.DeleteDirectory(scratch);
        }
    }

    private static async Task AssertSumsAsync(string path, Row[] rows, bool isStated = true)
    {
        await using VortexFile file = await VortexSession.Default.OpenAsync(path, cancellationToken: Ct);
        FieldStatistics Of(string name) => file.Statistics[file.DType.IndexOfField(name)];

        // Of an append onto a block that was not full, the sum may be left out; stated, it is right.
        void Same<T>(string name, T expected)
        {
            bool states = Of(name).TryGetSum(out T sum);
            Assert.True(states || !isStated, $"{name} has no sum.");
            Assert.True(!states || Equals(expected, sum), $"{name}: {sum} for {expected}.");
        }

        Same(nameof(Row.Rising), rows.Sum(static r => r.Rising));
        Same(nameof(Row.Any), rows.Sum(static r => r.Any));
        Same(nameof(Row.Some), rows.Sum(static r => (long)(r.Some ?? 0)));
        Same(nameof(Row.Small), (ulong)rows.Sum(static r => (long)r.Small));
        Same(nameof(Row.Same), rows.Sum(static r => (long)r.Same));
        Same(nameof(Row.Price), rows.Sum(static r => r.Price));
        Assert.Equal(rows.Length < 4, Of(nameof(Row.Huge)).TryGetSum(out ulong _));
        Assert.False(Of(nameof(Row.Float)).HasSum);

        Assert.Equal(rows.Sum(static r => r.Any), await file.Scan<Row>().SumAsync(r => r.Any, Ct));
        Assert.Equal(rows.Sum(static r => r.Price), await file.Scan<Row>().SumAsync(r => r.Price, Ct));
        Assert.Equal(rows.Where(static r => r.Any > 0).Sum(static r => r.Any), await file.Scan<Row>().Where(r => r.Any > 0).SumAsync(r => r.Any, Ct));
    }

    private static Row[] Rows(int count, int seed)
    {
        Random random = new Random(seed);
        Row[] rows = new Row[count];
        for (int row = 0; row < count; row++)
        {
            rows[row] = new Row(
                (3L * row) - 50_000, random.NextInt64(-1L << 40, 1L << 40), row % 5 == 3 ? null : random.Next(-1_000, 1_000), (uint)random.Next(),
                7, ulong.MaxValue / 4, random.Next(-100_000, 1_000_000) / 100m, random.NextDouble());
        }

        return rows;
    }

    private static async Task WriteAsync(string path, Row[] rows, int degree)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using VortexFileWriter writer = session.CreateWriter<Row>(path);
        await writer.WriteAsync<Row>(rows, Ct);
        await writer.CompleteAsync(Ct);
    }

    [VortexRecord]
    public partial record struct Row(long Rising, long Any, int? Some, uint Small, short Same, ulong Huge, [VortexColumn(Precision = 12, Scale = 2)] decimal Price, double Float);
}
