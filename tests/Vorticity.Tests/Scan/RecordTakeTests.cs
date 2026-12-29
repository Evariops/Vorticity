using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Scan;

/// <summary>
/// Rows taken by their places as records: those rows, in the order of the file, their texts and their nulls with them,
/// alone or under a filter, and no more of the file read as rows than they are.
/// </summary>
public sealed partial class RecordTakeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RowsTakenByTheirPlacesAreTheRecordsWritten()
    {
        Reading[] rows = [.. Enumerable.Range(0, 200_000).Select(static i => new Reading(i, i % 9 == 0 ? null : $"city {i * 7 % 60}", $"reading {i * 7_919L % 200_003:D7}", i % 5 == 0 ? null : i / 4.0))];
        string path = Path.Combine(Path.GetTempPath(), $"record-take-{Guid.NewGuid():N}.vortex");
        try
        {
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Reading>(path))
            {
                await writer.WriteAsync<Reading>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            Random random = new Random(3);
            long[] places = [0, 1_023, 1_024, 199_999, .. Enumerable.Range(0, 300).Select(_ => (long)random.Next(rows.Length))];
            places = [.. places.Distinct().Order()];
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            Scan<Reading> taken = file.Scan<Reading>().Rows(places);
            Assert.Equal(places.Select(p => rows[p]), await taken.ToRecordsAsync(Ct).ToListAsync(Ct));
            Assert.Equal(
                places.Select(p => rows[p]).Where(r => r.Level > 20_000),
                await file.Scan<Reading>().Rows(places).Where(r => r.Level > 20_000).ToRecordsAsync(Ct).ToListAsync(Ct));

            // Every row, a dictionary's texts copied from its codes, made once for all the rows of a batch.
            List<Reading> all = await file.Scan<Reading>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(rows, all);
            Assert.Same(all[10].City, all[10 + (60 * 20)].City);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [VortexRecord]
    public partial record struct Reading(int Number, string? City, string Name, double? Level);
}
