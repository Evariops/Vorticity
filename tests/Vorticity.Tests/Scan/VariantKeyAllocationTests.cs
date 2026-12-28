// A key of a variant read as one class over rows that hold it as another, or as a value of its own the shredding left out,
// is found in the bytes the chunk's decode laid, without an array a row.
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Scan;

[Collection(nameof(AllocationCollection))]
[Trait("Category", "RunsAlone")]
public sealed partial class VariantKeyAllocationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A group by a key of texts, read as an integer too, over sixty thousand rows: less than a byte a row allocated, where an
    /// array a row was nearly two megabytes.
    /// </summary>
    [Fact]
    public async Task AKeyReadInTwoClassesAllocatesNothingARow()
    {
        ReleaseOnlyCeilings.Require();
        await using VortexSession session = VortexSession.Create(o => o.MaxDegreeOfParallelism = 1);
        string path = await PartialChunkReadTests.WriteAsync(session);
        try
        {
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            long least = long.MaxValue;
            for (int run = 0; run < 6; run++)
            {
                long before = GC.GetTotalAllocatedBytes(precise: true);
                var groups = await file.Scan<PartialChunkReadTests.Span>()
                    .GroupBy(r => (r.Attributes["pod"].AsString(), r.Attributes["pod"].AsInt64()))
                    .Select(g => (g.Key.Item1, g.Key.Item2, g.Count()))
                    .As<Pod>().ToRecordsAsync(Ct).ToListAsync(Ct);
                least = Math.Min(least, GC.GetTotalAllocatedBytes(precise: true) - before);
                Assert.Equal(PartialChunkReadTests.Rows.Length, groups.Sum(group => group.Rows));
                Assert.All(groups, group => Assert.Null(group.Whole));
            }

            Assert.True(least < PartialChunkReadTests.Rows.Length, $"{least:N0} bytes allocated grouping {PartialChunkReadTests.Rows.Length:N0} rows by a key of texts");
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [VortexRecord]
    public partial record struct Pod(string? Text, long? Whole, long Rows);
}
