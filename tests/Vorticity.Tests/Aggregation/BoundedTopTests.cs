// The first groups of an order on their key, or on a column's extreme: once some lane holds as many as the question takes, a range
// about to be read leaves out the rows past the worst of them, by their zones first, and reads no other column of those blocks.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class BoundedTopTests
{
    private const int Rows = 600_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task TheFirstGroupsAreThoseOfEveryRow(int degree)
    {
        Random random = new Random(9);
        Row[] rows = new Row[Rows];
        for (int row = 0; row < Rows; row++)
        {
            // Times climb, roughly; users, stores and values come in no order.
            rows[row] = new Row(
                (row / 40L) + random.Next(50), random.Next(200_000) - 100_000, (uint)random.Next(150_000), row % 11 == 0 ? null : random.Next(90_000),
                DateTime.UnixEpoch.AddSeconds((row / 100) + random.Next(20)), random.NextInt64(-1L << 50, 1L << 50));
        }

        string scratch = TestScratch.Create("vorticity-bounded-");
        try
        {
            string path = Path.Combine(scratch, "rows.vortex");
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using (VortexFileWriter writer = session.CreateWriter<Row>(path))
            {
                await writer.WriteAsync<Row>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);

            foreach (bool last in new[] { false, true })
            {
                Assert.Equal(
                    First(rows, static r => r.Time, last, 25).Select(static g => new Total(g.Key, g.Count(), g.Sum(static r => r.Value))),
                    await (last ? file.Scan<Row>().GroupBy(r => r.Time).OrderByDescending(g => g.Key) : file.Scan<Row>().GroupBy(r => r.Time).OrderBy(g => g.Key)).Take(25).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))).As<Total>().ToRecordsAsync(Ct).ToListAsync(Ct));
                Assert.Equal(
                    First(rows, static r => r.User, last, 45).Skip(5).Select(static g => new ByUser(g.Key, g.Count())),
                    await (last ? file.Scan<Row>().GroupBy(r => r.User).OrderByDescending(g => g.Key) : file.Scan<Row>().GroupBy(r => r.User).OrderBy(g => g.Key)).Skip(5).Take(40).Select(g => (g.Key, g.Count())).As<ByUser>().ToRecordsAsync(Ct).ToListAsync(Ct));
                Assert.Equal(
                    First(rows.Where(static r => r.Value > 0), static r => r.Store, last, 10).Select(static g => new ByStore(g.Key, g.Count())),
                    await (last ? file.Scan<Row>().Where(r => r.Value > 0).GroupBy(r => r.Store).OrderByDescending(g => g.Key) : file.Scan<Row>().Where(r => r.Value > 0).GroupBy(r => r.Store).OrderBy(g => g.Key)).Take(10).Select(g => (g.Key, g.Count())).As<ByStore>().ToRecordsAsync(Ct).ToListAsync(Ct));
                Assert.Equal(
                    First(rows.Where(static r => r.Some is not null), static r => r.Some, last, 12).Select(static g => new BySome(g.Key, g.Count())),
                    await (last ? file.Scan<Row>().GroupBy(r => r.Some).OrderByDescending(g => g.Key) : file.Scan<Row>().GroupBy(r => r.Some).OrderBy(g => g.Key)).Take(12).Select(g => (g.Key, g.Count())).As<BySome>().ToRecordsAsync(Ct).ToListAsync(Ct));
                Assert.Equal(
                    First(rows, static r => r.At, last, 7).Select(static g => new ByTime(g.Key, g.Count())),
                    await (last ? file.Scan<Row>().GroupBy(r => r.At).OrderByDescending(g => g.Key) : file.Scan<Row>().GroupBy(r => r.At).OrderBy(g => g.Key)).Take(7).Select(g => (g.Key, g.Count())).As<ByTime>().ToRecordsAsync(Ct).ToListAsync(Ct));
            }

            Assert.Equal(
                rows.GroupBy(static r => r.User).Select(static g => new ByUser(g.Key, g.Max(static r => r.Value))).OrderByDescending(static g => g.Count).Take(15),
                await file.Scan<Row>().GroupBy(r => r.User).OrderByDescending(g => g.Max(r => r.Value)).Take(15).Select(g => (g.Key, g.Max(r => r.Value))).As<ByUser>().ToRecordsAsync(Ct).ToListAsync(Ct));
            Assert.Equal(
                rows.GroupBy(static r => r.User).Select(static g => new ByUser(g.Key, g.Min(static r => r.Value))).OrderBy(static g => g.Count).Take(15),
                await file.Scan<Row>().GroupBy(r => r.User).OrderBy(g => g.Min(r => r.Value)).Take(15).Select(g => (g.Key, g.Min(r => r.Value))).As<ByUser>().ToRecordsAsync(Ct).ToListAsync(Ct));

            // A key that climbs with the rows: past the first range, its zones leave every block out. Lanes that begin at once may each read one first.
            Vorticity.Aggregation first = file.Scan<Row>().GroupBy(r => r.Time).OrderBy(g => g.Key).Take(25).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value)));
            await foreach (Columns<Total> _ in first.As<Total>().WithCancellation(Ct))
            {
            }

            Assert.InRange(first.Metrics.BlocksDecoded, 1, degree == 1 ? Rows / 8_192 / 2 : long.MaxValue);
        }
        finally
        {
            Refusals.DeleteDirectory(scratch);
        }
    }

    private static IEnumerable<IGrouping<TKey, Row>> First<TKey>(IEnumerable<Row> rows, Func<Row, TKey> key, bool last, int take) =>
        (last ? rows.GroupBy(key).OrderByDescending(static g => g.Key) : rows.GroupBy(key).OrderBy(static g => g.Key)).Take(take);

    [VortexRecord]
    public partial record struct Row(long Time, int User, uint Store, int? Some, DateTime At, long Value);

    [VortexRecord]
    public partial record struct Total(long Time, long Count, long Value);

    [VortexRecord]
    public partial record struct ByUser(int User, long Count);

    [VortexRecord]
    public partial record struct ByStore(uint Store, long Count);

    [VortexRecord]
    public partial record struct BySome(int? Some, long Count);

    [VortexRecord]
    public partial record struct ByTime(DateTime At, long Count);
}
