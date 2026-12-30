using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// Distinct counts of columns whose values hardly repeat, by a key of a few hundred: they count what LINQ counts, on one lane
/// and several, for integers, floats and texts, with room for their pairs and without.
/// </summary>
public sealed partial class ManyPairsTests
{
    [Theory]
    [InlineData(1, 0)]
    [InlineData(4, 0)]
    [InlineData(1, 48)]
    [InlineData(4, 48)]
    public async Task AGroupByCountsItsPairsWithRoomAndWithout(int degree, int budgetMegabytes)
    {
        const int Rows = 700_000;
        Row[] rows = new Row[Rows];
        for (int i = 0; i < Rows; i++)
        {
            ulong mix = Mix((ulong)i);
            rows[i] = new Row(
                i % 97 == 0 ? null : (int)(mix % 500), (long)(mix >> 1) / 3, i % 11 == 0 ? null : (mix % 1_000 == 0 ? double.NaN : (mix >> 20) / 3.0), $"v{mix % 5_000_000}", (int)(mix >> 33));
        }

        string path = Path.Combine(AppContext.BaseDirectory, $"laid-{Guid.NewGuid():N}.vortex");
        try
        {
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                if (budgetMegabytes > 0)
                {
                    options.MemoryBudget = Budgets.Of((long)budgetMegabytes << 20);
                }
            });
            await using (VortexFileWriter writer = session.CreateWriter<Row>(path))
            {
                await writer.WriteAsync<Row>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            foreach (bool filtered in (bool[])[false, true])
            {
                Scan<Row> scan = filtered ? file.Scan<Row>().Where(r => r.Few > 1 << 28) : file.Scan<Row>();
                Vorticity.Aggregation query = scan.GroupBy(r => r.Key)
                    .Select(g => (g.Key, g.CountDistinct(x => x.Wide), g.CountDistinct(x => x.Real), g.CountDistinct(x => x.Text), g.Count()));
                List<Counts> got = [];
                await foreach (Counts counts in query.As<Counts>().ToRecordsAsync(Ct))
                {
                    got.Add(counts);
                }

                Assert.Equal(
                    rows.Where(r => !filtered || r.Few > 1 << 28).GroupBy(r => r.Key).Select(g => new Counts(
                        g.Key, g.Select(r => r.Wide).Distinct().Count(), g.Select(r => r.Real).Where(v => v is not null).Distinct().Count(), g.Select(r => r.Text).Distinct().Count(), g.Count()))
                        .OrderBy(c => c.Key),
                    got.OrderBy(c => c.Key));
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static ulong Mix(ulong value)
    {
        value *= 0x9E37_79B9_7F4A_7C15UL;
        value ^= value >> 32;
        value *= 0xBF58_476D_1CE4_E5B9UL;
        return value ^ (value >> 29);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public readonly partial record struct Row(int? Key, long Wide, double? Real, string Text, int Few);

    [VortexRecord]
    public readonly partial record struct Counts(int? Key, long Wide, long Real, long Text, long Rows);
}
