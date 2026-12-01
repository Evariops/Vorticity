// A text key under a filter, too many texts for a dictionary: the rows a filter keeps, gathered a chunk at a time, hashed
// and probed at home together (BytesKeys.Gathered), group as their values, a null key a group of its own.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class FilteredTextGroupTests
{
    private const int Rows = 120_000;

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AFilteredTextKeyGroupsAsItsValues(int degree)
    {
        Random random = new Random(41);
        Visit[] rows = new Visit[Rows];
        for (int i = 0; i < Rows; i++)
        {
            string? name = i % 101 == 0 ? null : $"visitor-{random.Next(30_000):D6}-{random.Next(3)}";
            rows[i] = new Visit(name, random.NextDouble());
        }

        string directory = Path.Combine(AppContext.BaseDirectory, "filtered-text-groups");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"visits-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        try
        {
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Visit>(path))
            {
                await writer.WriteAsync<Visit>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Dictionary<string, long> expected = rows.Where(r => r.Value < 0.4).GroupBy(r => r.Name ?? "<null>").ToDictionary(g => g.Key, g => (long)g.Count());
            Dictionary<string, long> counted = [];
            await foreach (Counted group in file.Scan<Visit>().Where(r => r.Value < 0.4).GroupBy(r => r.Name).Select(g => (g.Key, g.Count())).As<Counted>().ToRecordsAsync(Ct))
            {
                counted.Add(group.Name ?? "<null>", group.Count);
            }

            Assert.Equal(expected.OrderBy(p => p.Key, StringComparer.Ordinal), counted.OrderBy(p => p.Key, StringComparer.Ordinal));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public partial record struct Visit(string? Name, double Value);

    [VortexRecord]
    public partial record struct Counted(string? Name, long Count);
}
