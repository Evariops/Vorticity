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
    /// <summary>Twelve objects answer by their trees, read several at once on a cold handle: each read alone, one took 24 round trips in turn.</summary>
    [Fact]
    public async Task TheTreesOfTheObjectsAreReadSideBySide()
    {
        await using MemoryObjectStore inner = new MemoryObjectStore();
        (VortexDataset created, Sample[] rows) = await CreateAsync(inner, slices: 12, rollupFanout: 0);
        await created.DisposeAsync();

        InFlightStore store = new InFlightStore(inner);
        await using VortexSession session = VortexSession.Create(o => o.SegmentCache = new SegmentCache(0));
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions { Session = session }, Ct);
        long before = store.Reads;
        Vorticity.Aggregation flame = dataset.Scan<Sample>()
            .Where(r => r.Service == "checkout" && r.Type == "cpu" && r.At >= 0 && r.At < 12_000)
            .GroupByPrefixes(r => r.Stack, ListEnd.Last)
            .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Sum(r => r.Value)));
        List<Frame> frames = await flame.As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);

        AssertOracle(rows, "checkout", "cpu", 0, 12_000, frames);
        Assert.Equal(0, flame.Metrics.Rows);
        Assert.Equal(24, store.Reads - before);
        Assert.True(store.MostInFlight > 1, $"{store.MostInFlight} reads of objects in flight at most.");
    }

    /// <summary>A store whose reads of objects each take a few milliseconds, and which counts how many are in flight at once.</summary>
    private sealed class InFlightStore(IObjectStore inner) : ForwardingStore(inner)
    {
        private int _inFlight;
        private int _most;
        private long _reads;

        internal int MostInFlight => Volatile.Read(ref _most);

        internal long Reads => Interlocked.Read(ref _reads);

        public override async ValueTask<ObjectRead> ReadAsync(string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken) =>
            Held(key)
                ? await HeldAsync(() => Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken))
                : await Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken);

        public override async ValueTask<ObjectRead> ReadTailAsync(string key, Memory<byte> destination, CancellationToken cancellationToken) =>
            Held(key)
                ? await HeldAsync(() => Inner.ReadTailAsync(key, destination, cancellationToken))
                : await Inner.ReadTailAsync(key, destination, cancellationToken);

        private static bool Held(string key) => key.StartsWith("data/", StringComparison.Ordinal);

        private async ValueTask<ObjectRead> HeldAsync(Func<ValueTask<ObjectRead>> read)
        {
            Interlocked.Increment(ref _reads);
            int now = Interlocked.Increment(ref _inFlight);
            for (int most = Volatile.Read(ref _most); now > most; most = Volatile.Read(ref _most))
            {
                if (Interlocked.CompareExchange(ref _most, now, most) == most)
                {
                    break;
                }
            }

            try
            {
                await Task.Delay(5);
                return await read();
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }
}
