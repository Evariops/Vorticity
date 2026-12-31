using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Writing;

/// <summary>A writer where others hold all the memory of the process, from before its first row to after its last.</summary>
public sealed partial class WriterWithoutRoomTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Nothing makes room, neither the others nor what the writer lets go of: it writes shorter chunks, takes what a block needs
    /// all the same, and its file holds every row.
    /// </summary>
    [Fact]
    public async Task AFileIsWrittenThoughOthersHoldEverything()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-no-room-{Guid.NewGuid():N}.vortex");
        QueryMemoryBudget limit = Budgets.Of(48L << 20, process: null);
        Random random = new Random(3);
        Line[] rows = [.. Enumerable.Range(0, 60_000).Select(i => new Line(i, $"message {random.NextInt64():x16} {random.NextInt64():x16}", random.NextDouble()))];
        try
        {
            using IDisposable others = Budgets.Press(limit, limit.CeilingBytes);
            await using VortexSession session = VortexSession.Create(options => options.JobMemoryBudget = Budgets.Of(long.MaxValue / 4, limit));
            await using (VortexFileWriter writer = session.CreateWriter<Line>(path))
            {
                foreach (Line[] some in rows.Chunk(5_000))
                {
                    await writer.WriteAsync<Line>(some, Ct);
                }

                await writer.CompleteAsync(Ct);
            }

            Assert.Equal(limit.CeilingBytes, limit.ReservedBytes);
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            int at = 0;
            await foreach (Line row in file.Scan<Line>().ToRecordsAsync(Ct))
            {
                Assert.Equal(rows[at++], row);
            }

            Assert.Equal(rows.Length, at);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [VortexRecord]
    public partial record struct Line(long Id, string Message, double Value);
}
