// The pages of a partition's index a question reads before the object's last bytes: together, in one round, those of every
// value and column it seeks, up to 2 MiB of them, where each waited for the one before.
//
// THE ORACLE IS EACH VALUE SOUGHT ALONE: the places values find in every object together are those each finds by itself. The
// rounds are held by the store, so that their count is exact.
using System;
using System.Collections.Generic;
using System.IO.Hashing;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class PartitionIndexReadsTests
{
    private const int Rows = 1_000_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A partition of a million rows, whose index keeps the postings of an identifier over some thirty-five pages and where
    /// the values of three columns lie. On handles that read none of it: identifiers of four pages, two of them side by side,
    /// open the index and read them in one round of three requests, again with none, and with another page read it alone;
    /// identifiers of every page read them 2 MiB a round at most; three equalities, a column each, read their pages in one
    /// round, which give the granules each object's own index gives.
    /// </summary>
    [Fact]
    public async Task TheMissingPagesAQuestionSeeksAreReadTogether()
    {
        Random random = new Random(37);
        Row[] rows = [.. Enumerable.Range(0, Rows).Select(i => new Row(
            0, i, $"a{(i / 8_192 * 100) + random.Next(200)}", $"b{(i / 8_192 * 100) + random.Next(200)}", $"c{(i / 8_192 * 100) + random.Next(200)}"))];
        await using MemoryObjectStore memory = new MemoryObjectStore();
        LoggingStore logged = new LoggingStore(memory);
        await using RoundStore rounds = new RoundStore(logged);
        await using VortexDataset dataset = await VortexDataset.CreateAsync(rounds, Row.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Row.Day)),
                SortKey = [LayoutValue.Column(nameof(Row.Turn))],
                ObjectBytes = 2 << 20,
                MergeFanout = 4,
                CalmAfter = null,
            },
            ContentsObjectBytes = 0,
            SheetObjectBytes = 0,
            Identifiers = [nameof(Row.Turn)],
        }, Ct);
        // Each part's rows between the others': the consolidation merges them, and writes the index as it does.
        for (int part = 0; part < 4; part++)
        {
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Row>([.. rows.Where(row => row.Turn % 4 == part)], Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        await dataset.ConsolidateAsync(Ct);
        List<PositionedObject> objects = await dataset.ScanBuilder().ObjectsAsync(Ct).ToListAsync(Ct);
        Assert.True(objects.Count > 1, $"{objects.Count} objects");

        // The pages before the index's last bytes, and an identifier of each.
        PartitionIndexEntry entry = (await dataset.Snapshot.PartitionIndexAsync(PartitionLookup.PartitionOf(dataset.Snapshot, objects[0]), Ct))!;
        await using ISegmentReader reader = await SealedObjectStore.OpenDataAsync(memory, entry.ObjectKey, entry.Uid, entry.Bytes, Ct);
        PartitionIndex index = await PartitionPostings.ReadAsync(reader, Ct);
        PartitionIndex.Entry turns = index.Of(nameof(Row.Turn), PartitionIndex.EntryKind.Postings)!;
        long last = entry.Bytes - ObjectStoreSource.TailBytes;
        long[] turnOf = new long[turns.Pages.Count];
        Array.Fill(turnOf, -1);
        for (long turn = 0; turn < Rows; turn++)
        {
            turnOf[turns.PageOf(XxHash3.HashToUInt64(BitConverter.GetBytes(turn)))] = turn;
        }

        int pages = turns.Pages.Count(page => page.Offset < last);
        Assert.DoesNotContain(-1, turnOf[..pages]);

        // Four pages: the open, then a round of three requests, the two side by side joined; asked again, none.
        long[] four = [turnOf[0], turnOf[1], turnOf[12], turnOf[24]];
        await using (VortexSession session = VortexSession.Create(_ => { }))
        await using (VortexDataset cold = await ColdAsync(rounds, dataset, session, entry))
        {
            uint[][] together = await rounds.RoundsAsync(() => PlacesAsync(cold, objects, four), [1, 3], Ct);
            uint[][] again = await rounds.RoundsAsync(() => PlacesAsync(cold, objects, four), [], Ct);
            Assert.Equal(together, again);
            await HoldAsync(cold, objects, four, together);

            logged.Reads.Clear();
            await rounds.RoundsAsync(() => PlacesAsync(cold, objects, turnOf[..3]), [1], Ct);
            Assert.InRange(Assert.Single(logged.Reads).Length, turns.Pages[2].Length, turns.Pages[2].Length + 128);
        }

        // Every page: 2 MiB of them a round, side by side, so a request each.
        long[] every = turnOf[..pages];
        await using (VortexSession session = VortexSession.Create(_ => { }))
        await using (VortexDataset cold = await ColdAsync(rounds, dataset, session, entry))
        {
            logged.Reads.Clear();
            uint[][] together = await rounds.RoundsAsync(() => PlacesAsync(cold, objects, every), [1, 1, 1], Ct);
            Assert.All(logged.Reads, static read => Assert.InRange(read.Length, 1, (2 << 20) + 128));
            await HoldAsync(cold, objects, every, together);
        }

        // Three columns' equalities, each on a value of its first page, which the index's last bytes do not hold.
        string[] names = [nameof(Row.A), nameof(Row.B), nameof(Row.C)];
        int[] fields = [.. names.Select(name => dataset.Snapshot.Schema.DType.IndexOfField(name))];
        VortexExpr[] equals = [.. names.Select(name =>
        {
            PartitionIndex.Entry located = index.Of(name, PartitionIndex.EntryKind.Locate)!;
            Assert.True(located.Pages[0].Offset < last, $"the values of {name} lie in the last bytes");
            string value = Enumerable.Range(0, 200).Select(i => $"{name.ToLowerInvariant()}{i}").First(value => located.PageOf(XxHash3.HashToUInt64(Encoding.UTF8.GetBytes(value))) == 0);
            return Expr.Eq(Expr.Field(name), Expr.Literal(FilterLiteral.From(value)));
        })];
        await using (VortexSession session = VortexSession.Create(_ => { }))
        await using (VortexDataset cold = await ColdAsync(rounds, dataset, session, entry))
        {
            PartitionLocates locates = PartitionLocates.Of(cold, cold.Snapshot, Expr.And(Expr.And(equals[0], equals[1]), equals[2]), [.. fields])!;
            IValueGranules?[]?[] found = await rounds.RoundsAsync(
                async () =>
                {
                    IValueGranules?[]?[] of = new IValueGranules?[]?[objects.Count];
                    for (int i = 0; i < of.Length; i++)
                    {
                        of[i] = await locates.LocatesAsync(objects[i], Ct);
                    }

                    return of;
                },
                [1, 1], Ct);
            for (int i = 0; i < found.Length; i++)
            {
                ColumnLocate?[] own = await cold.ReadLocatesAsync(objects[i].Entry, fields, Ct);
                for (int c = 0; c < fields.Length; c++)
                {
                    ulong[]? viaPages = GranuleAlgebra.May(equals[c], cold.Snapshot.Schema.DType, _ => found[i]![c], own[c]!.Granules);
                    ulong[]? viaOwn = GranuleAlgebra.May(equals[c], cold.Snapshot.Schema.DType, _ => own[c], own[c]!.Granules);
                    Assert.Equal(viaOwn, viaPages);
                }
            }
        }
    }

    /// <summary>A handle that read nothing of the partition's index <paramref name="entry"/>, whose entry its version found.</summary>
    private static async Task<VortexDataset> ColdAsync(RoundStore store, VortexDataset dataset, VortexSession session, PartitionIndexEntry entry)
    {
        VortexDataset cold = await VortexDataset.OpenAsync(store, dataset.Options with { Session = session }, Ct);
        PositionedObject first = await cold.ScanBuilder().ObjectsAsync(Ct).FirstAsync(Ct);
        PartitionIndexEntry? found = await cold.Snapshot.PartitionIndexAsync(PartitionLookup.PartitionOf(cold.Snapshot, first), Ct);
        Assert.Equal(entry.ObjectKey, found!.ObjectKey);
        return cold;
    }

    /// <summary>The places in each of <paramref name="objects"/> of <paramref name="turns"/>, sought together by a lookup of their own.</summary>
    private static async Task<uint[][]> PlacesAsync(VortexDataset dataset, List<PositionedObject> objects, long[] turns)
    {
        PartitionLookup lookup = PartitionLookup.Of(
            dataset, dataset.Snapshot, Expr.In(Expr.Field(nameof(Row.Turn)), [.. turns.Select(static turn => FilterLiteral.From(turn))]))!;
        uint[][] places = new uint[objects.Count][];
        for (int i = 0; i < places.Length; i++)
        {
            places[i] = (await lookup.BlocksAsync(objects[i], Ct))!.Value.Blocks;
        }

        return places;
    }

    /// <summary>The places <paramref name="together"/> of <paramref name="turns"/> are those each finds alone, one at least.</summary>
    private static async Task HoldAsync(VortexDataset dataset, List<PositionedObject> objects, long[] turns, uint[][] together)
    {
        SortedSet<uint>[] alone = [.. objects.Select(static _ => new SortedSet<uint>())];
        foreach (long turn in turns)
        {
            uint[][] places = await PlacesAsync(dataset, objects, [turn]);
            Assert.Contains(places, static of => of.Length > 0);
            for (int i = 0; i < places.Length; i++)
            {
                alone[i].UnionWith(places[i]);
            }
        }

        Assert.Equal(alone.Select(static places => places.ToArray()), together);
    }

    [VortexRecord]
    public partial record struct Row(int Day, long Turn, string A, string B, string C);
}
