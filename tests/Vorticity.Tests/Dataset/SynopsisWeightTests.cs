// What a handle's memory counts of what it parsed of an object's regions, against what the parse allocated: where the values
// of a column or of a shredded key lie, whose region is kept as it is beside where its values start and one in eight whole,
// and a column's geometry, whose starts take about two bytes in the region and eight in memory.
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Dataset;
using Vorticity.Indexes;
using Vorticity.Types.Variants;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class SynopsisWeightTests
{
    private const string Prefix = "/tenants/of/this/service/and/their/calls/";

    // The objects themselves and a list the parse fills and drops: what the weights leave out.
    private const long Aside = 512;

    private static readonly DateTime Start = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The index of 5 000 values that share a long prefix weighs its region and what reading it allocated, less than twenty
    /// bytes a value where their bytes are 45.
    /// </summary>
    [Fact]
    public void ALocateWeighsWhatItHolds()
    {
        const int Count = 5_000;
        byte[]?[] values = [.. Enumerable.Range(0, Count).Select(static v => System.Text.Encoding.UTF8.GetBytes($"{Prefix}{v:D5}"))];
        int[] starts = [.. Enumerable.Range(0, Count + 1)];
        int[] granules = [.. Enumerable.Range(0, Count).Select(static v => v / 10)];
        byte[] region = ColumnLocate.ToBytes(Count / 10 * 16L, 16, new ArrayValues(values), starts, granules, most: 8);
        (ColumnLocate? locate, long allocated) = LeastAllocated(() => ColumnLocate.From(region));
        Assert.NotNull(locate);
        Assert.InRange(locate.Bytes, region.Length + allocated - Aside, region.Length + allocated);
        Assert.True(locate.Bytes < 20 * Count, $"{locate.Bytes} bytes held of a region of {region.Length}");
    }

    /// <summary>
    /// What <paramref name="read"/> gives, and the fewest bytes a call of it allocated. A block it borrows and gives back is
    /// the process's: one another test took in between, or that a collection let go, is allocated again, 16 KiB that the
    /// parsed index does not hold. That only ever adds.
    /// </summary>
    private static (T? Read, long Allocated) LeastAllocated<T>(Func<T?> read)
        where T : class
    {
        T? made = null;
        long least = long.MaxValue;
        for (int call = 0; call < 8; call++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            made = read();
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return (made, least);
    }

    /// <summary>The geometry of 40 chunks of 400 granules weighs its region and what reading it allocated, its starts among it.</summary>
    [Fact]
    public void MarksWeighWhatTheyHold()
    {
        ChunkGeometry[] chunks = [.. Enumerable.Range(0, 40).Select(static c => new ChunkGeometry(
            new byte[200],
            c % 4 == 0 ? [] : [new ChunkMark(1, [.. Enumerable.Range(0, 400).Select(static g => g * 1_000L)]), new ChunkMark(2, [.. Enumerable.Range(0, 400).Select(static g => g * 90L)])]))];
        byte[] region = new ColumnMarks(8_192, chunks).ToBytes();
        (ColumnMarks? marks, long allocated) = LeastAllocated(() => ColumnMarks.From(region));
        Assert.NotNull(marks);

        // The list of a chunk's marks is copied out of the one the parse fills, a header a chunk that has some. An array is
        // weighed with the header of a 64-bit process, 24 bytes where a 32-bit one's takes 12.
        int over = Environment.Is64BitProcess ? 0 : chunks.Length * 12;
        Assert.InRange(marks.Bytes, region.Length + allocated - Aside - (chunks.Length * 24), region.Length + allocated + over);
        Assert.True(marks.Bytes > 2 * region.Length, $"{marks.Bytes} bytes held of a region of {region.Length}");
    }

    /// <summary>
    /// A day's rows of 40 services, each with endpoints and routes of its own, and messages compressed by FSST, consolidated
    /// into an object: a handle that reads where the endpoints lie, then where the routes do, then the columns' geometry
    /// holds, each time, as many bytes more as what it read holds in memory.
    /// </summary>
    [Fact]
    public async Task AHandleCountsWhatItsSynopsesHold()
    {
        Random random = new Random(0x5E);
        Row[] rows = [.. Enumerable.Range(0, 60_000).Select(i => new Row(
            $"svc-{i % 40:D2}",
            Start.AddMilliseconds(i * 37L),
            $"{Prefix}{i % 40:D2}/{i / 40 % 50:D4}",
            Variant.Object(("route", Variant.From($"{Prefix}routes/{i % 40:D2}/{i / 40 % 30:D4}"))),
            $"GET /api/v2/items/{random.Next(100_000)}?page={random.Next(50)} HTTP/1.1 200"))];
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using (VortexDataset written = await VortexDataset.CreateAsync(store, Row.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Row.At)).Truncate(CalendarUnit.Day),
                SortKey = [LayoutValue.Column(nameof(Row.Service)), LayoutValue.Column(nameof(Row.At))],
                IndexedPrefix = 1,
                ObjectBytes = 256 << 20,
                MergeFanout = 4,
                CalmAfter = null,
            },
            ContentsObjectBytes = 0,
            SheetObjectBytes = 0,
            Write = new VortexWriteOptions
            {
                BlockRows = 1_024,
                Hints = ImmutableDictionary<string, EncodingHint>.Empty.Add(nameof(Row.Message), EncodingHint.Fsst),
            },
        }, Ct))
        {
            foreach (Row[] half in (Row[][])[rows[..30_000], rows[30_000..]])
            {
                await using ObjectDraft draft = written.StartObject();
                await draft.Writer.WriteAsync<Row>(half, Ct);
                await written.AppendAsync(draft, Ct);
            }

            await written.ConsolidateAsync(Ct);
        }

        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions(), Ct);
        PositionedObject held = await dataset.ScanBuilder().ObjectsAsync(Ct).SingleAsync(Ct);
        ObjectContents contents = held.Entry.Contents!;
        long before = Held(dataset);

        ColumnLocate endpoints = (await dataset.ReadLocatesAsync(held.Entry, [2], Ct))[0]!;
        Assert.Equal(40 * 50, endpoints.Count);
        Assert.Equal(endpoints.Bytes, Held(dataset) - before);
        Assert.InRange(endpoints.Bytes, contents.LocateOf(2)!.Value.Length + 1, 20L * endpoints.Count);

        before = Held(dataset);
        ColumnLocate routes = (await dataset.ReadPathLocatesAsync(held.Entry, [(3, "route", PathClass.String)], Ct))[0]!;
        Assert.Equal(40 * 30, routes.Count);
        Assert.Equal(routes.Bytes, Held(dataset) - before);

        before = Held(dataset);
        ColumnMarks?[] marks = await dataset.ReadMarksAsync(held.Entry, [0, 1, 2, 3, 4], Ct);
        Assert.True(marks.Sum(static column => column!.Chunks.Sum(static chunk => chunk.Marks.Length)) > 0, "no chunk keeps marks");
        long geometry = marks.Sum(static column => column!.Bytes);
        Assert.Equal(geometry, Held(dataset) - before);
        Console.WriteLine(
            $"SYNOPSES: endpoints {contents.LocateOf(2)!.Value.Length} bytes stored, {endpoints.Bytes} held; "
            + $"routes {contents.PathLocateOf(3, "route", PathClass.String)!.Value.Length}, {routes.Bytes}; "
            + $"geometry {contents.Marks.Sum(static region => (long)region.Length)}, {geometry}");
    }

    private static long Held(VortexDataset dataset) => ((IHeldMemory)dataset).HeldBytes;

    [VortexRecord]
    public partial record struct Row(string Service, DateTime At, string Endpoint, Variant Attributes, string Message);
}
