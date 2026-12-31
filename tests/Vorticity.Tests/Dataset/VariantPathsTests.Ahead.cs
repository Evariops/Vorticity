// What a question for the paths of a variant column asks of a store whose read is a round trip: the chunks its rows lie in side
// by side, where they were asked one after the other, and each once, however many granules of a chunk it reads again.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.IO;
using Vorticity.Types.Variants;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class VariantPathsTests
{
    /// <summary>An exact census over objects of many chunks, a granule each: several of their reads are in flight at once.</summary>
    [Fact]
    public async Task TheChunksACensusReadsAreAskedSideBySide()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        List<Event> rows = await FilledAsync(store, granuleRows: 1024);
        await using InFlightStore late = new InFlightStore(store);
        await using VortexSession session = VortexSession.Create(static options => options.MaxDegreeOfParallelism = 1);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(late, new DatasetOptions { Session = session }, Ct);

        VariantPaths found = await Scan(dataset, r => r.Source == 2).PathsAsync(r => r.Attributes, new PathsOptions { Exact = true }, Ct);

        Assert.True(found.Exact && found.Complete);
        Assert.Equal(Sorted(Truth(rows.Where(r => r.Source == 2), r => r.Attributes)), Sorted(found.ToDictionary(Key, path => path.Rows)));
        Assert.True(late.MostInFlight >= 4, $"{late.MostInFlight} reads at most in flight of {late.DataReads}");
    }

    /// <summary>
    /// A filter that leaves out a row of a granule in twenty: the granules it cuts are read again to say which paths their kept
    /// rows hold, several of a chunk, and each range of the object is asked of the store once, several at a time.
    /// </summary>
    [Fact]
    public async Task TheGranulesReadAgainOfAChunkAskTheStoreForItOnce()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        List<Event> rows = await FilledAsync(store, granuleRows: 64);

        // Long enough for a lane of a busy machine to ask for the next ones before the first is there.
        await using InFlightStore late = new InFlightStore(store, milliseconds: 25);
        await using RangesAsked asked = new RangesAsked(late);
        await using VortexSession session = VortexSession.Create(static options => options.MaxDegreeOfParallelism = 1);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(asked, new DatasetOptions { Session = session }, Ct);

        VariantPaths found = await Scan(dataset, r => r.Source != 9).PathsAsync(r => r.Attributes, cancellationToken: Ct);

        Dictionary<string, long> truth = Truth(rows.Where(r => r.Source != 9), r => r.Attributes);
        Assert.True(found.Complete);
        Assert.Equal(Sorted(truth).Select(path => path.Key), Sorted(found.ToDictionary(Key, path => path.Rows)).Select(path => path.Key));
        Assert.All(found.Where(path => path.Exact), path => Assert.Equal(truth[Key(path)], path.Rows));
        Assert.True(found.Reading.EdgeGranules >= 4, $"{found.Reading}");
        Assert.All(asked.Ranges.GroupBy(range => range), range => Assert.True(range.Count() == 1, $"{range.Key} asked {range.Count()} times"));
        Assert.True(late.MostInFlight >= 4, $"{late.MostInFlight} reads at most in flight of {late.DataReads}");
    }

    /// <summary>
    /// Two hours of rows whose attributes hold a text no codec shortens, an object an hour over many chunks, with its path
    /// directory; the source 9 in one row in 1 280, which alone holds the key <c>odd</c>, and in no other.
    /// </summary>
    private static async Task<List<Event>> FilledAsync(IObjectStore store, int granuleRows)
    {
        Random random = new Random(67);
        List<Event> rows = [];
        for (int row = 0; row < 25_600; row++)
        {
            bool odd = row % 1_280 == 7;
            (string, Variant) note = ("note", Variant.From(Convert.ToHexString(System.Security.Cryptography.SHA512.HashData(BitConverter.GetBytes(row)))));
            rows.Add(new Event(
                Noon.AddSeconds(row / 4.0), odd ? 9 : random.Next(6),
                odd ? Variant.Object(note, ("odd", Variant.From(row))) : Variant.Object(note, ($"m{row / 1000}", Variant.From(row))), null));
        }

        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Event.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Event.At)).Truncate(CalendarUnit.Hour),
                SortKey = [LayoutValue.Column(nameof(Event.At))],
                Organization = LayoutOrganization.Leveled,
            },
            ContentsObjectBytes = 0,
            Write = new VortexWriteOptions { RowBlockSize = granuleRows },
            ChunkBytes = 64 << 10,
            PathDirectoryOnAppend = true,
        }, Ct);
        await using ObjectDraft draft = dataset.StartObject();
        await draft.Writer.WriteAsync<Event>([.. rows], Ct);
        await dataset.AppendAsync(draft, Ct);
        return rows;
    }

    /// <summary>A store that notes the ranges of data objects it is asked for.</summary>
    private sealed class RangesAsked(IObjectStore inner) : ForwardingStore(inner)
    {
        internal ConcurrentBag<(string Key, long Offset, int Length)> Ranges { get; } = [];

        public override ValueTask<ObjectRead> ReadAsync(string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken)
        {
            if (key.StartsWith("data/", StringComparison.Ordinal))
            {
                Ranges.Add((key, offset, destination.Length));
            }

            return Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken);
        }
    }
}
