// A distinct count by a key whose rows lie together: each lane meets a few groups of many values first, and many groups in all, more
// than the memory holds the counts of. It answers all the same.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class ManyHeavyGroupsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1, 150_000, 30)]
    [InlineData(4, 150_000, 30)]
    [InlineData(4, 12_000, 300)]
    public async Task CountsOfManyGroupsOfManyValuesAnswer(int degree, int groups, int each)
    {
        string scratch = TestScratch.Create("vorticity-heavy-");
        try
        {
            string path = Path.Combine(scratch, "rows.vortex");
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path))
            {
                Row[] rows = new Row[60_000];
                long at = 0;
                while (at < (long)groups * each)
                {
                    int count = (int)Math.Min(rows.Length, ((long)groups * each) - at);
                    for (int i = 0; i < count; i++, at++)
                    {
                        rows[i] = new Row((at / each) * 7_919, at * 48_271 % 1_000_003, $"{at / each:x}");
                    }

                    await writer.WriteAsync<Row>(rows.AsSpan(0, count).ToArray(), Ct);
                }

                await writer.CompleteAsync(Ct);
            }

            QueryMemoryBudget budget = Budgets.Of(4L << 20);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
                options.ScratchDirectory = scratch;
            });
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            long met = 0;
            await foreach (Counted counted in file.Scan<Row>().GroupBy(r => r.Name).Select(g => (g.Key, g.CountDistinct(r => r.Value), g.Count())).As<Counted>().ToRecordsAsync(Ct))
            {
                Assert.Equal((each, each), (counted.Values, counted.Rows));
                met++;
            }

            Assert.Equal(groups, met);
            Assert.InRange(budget.PeakBytes, 1, budget.CeilingBytes);
        }
        finally
        {
            Refusals.DeleteDirectory(scratch);
        }
    }

    [VortexRecord]
    public partial record struct Row(long Key, long Value, string Name);

    [VortexRecord]
    public partial record struct Counted(string Name, long Values, long Rows);
}
