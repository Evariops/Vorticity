// The paths of the objects that answer a group by prefixes are read ahead of their turn, side by side, where each object's
// two round trips cold, its directory then its region, waited on the object before.
//
// THE ORACLE IS LINQ OVER THE ROWS WRITTEN, AND THE STORE: the answer is LINQ's, no row is read, and the store says how
// many reads of objects were in flight at once.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class ListPathsTests
{
    /// <summary>Twelve objects answer by their trees at one lane, read several at once on a cold handle: each read alone, one took 24 round trips in turn.</summary>
    [Fact]
    public async Task TheTreesOfTheObjectsAreReadSideBySide()
    {
        await using MemoryObjectStore inner = new MemoryObjectStore();
        (VortexDataset created, Sample[] rows) = await CreateAsync(inner, slices: 12, rollupFanout: 0);
        await created.DisposeAsync();

        InFlightStore store = new InFlightStore(inner);
        await using VortexSession session = VortexSession.Create(o =>
        {
            o.MaxDegreeOfParallelism = 1;
            o.SegmentCache = new SegmentCache(0);
        });

        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions { Session = session }, Ct);
        long before = store.DataReads;
        Vorticity.Aggregation flame = dataset.Scan<Sample>()
            .Where(r => r.Service == "checkout" && r.Type == "cpu" && r.At >= 0 && r.At < 12_000)
            .GroupByPrefixes(r => r.Stack, ListEnd.Last)
            .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Sum(r => r.Value)));
        List<Frame> frames = await flame.As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);

        AssertOracle(rows, "checkout", "cpu", 0, 12_000, frames);
        Assert.Equal(0, flame.Metrics.Rows);
        Assert.Equal(24, store.DataReads - before);
        Assert.True(store.MostInFlight > 1, $"{store.MostInFlight} reads of objects in flight at most.");
    }
}
