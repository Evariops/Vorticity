using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Dataset;
using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Layouts;
using Vorticity.Tests.Buffers;
using Vorticity.Tests.File;
using Xunit;

namespace Vorticity.Tests.Dataset;

/// <summary>
/// The region of a chunk's size that a span's granules are laid in: taken for a chunk read by its granules alone, and of
/// which the decode reads the bytes laid and no other.
/// </summary>
/// <remarks>The pool's watch is the process's, so the tests run alone.</remarks>
[Collection(nameof(SharedPoolCollection))]
[Trait("Category", "RunsAlone")]
public sealed partial class SpanReadRegionTests : IClassFixture<SpanReadRegionTests.Fixture>
{
    /// <summary>The encodings the fixture's columns are stored in, whose granules are read alone.</summary>
    private static readonly HashSet<string> Walked =
    [
        "vortex.primitive", "fastlanes.bitpacked", "fastlanes.for", "vortex.zigzag", "vortex.alp", "vortex.alprd", "vortex.dict", "vortex.fsst",
        "vortex.decimal_byte_parts", "vortex.ext", "vortex.variant", "vortex.parquet.variant", "vortex.struct",
    ];

    private readonly Fixture _fixture;

    public SpanReadRegionTests(Fixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// With every block the pool gives filled with garbage, each span's rows are those of a whole read, over columns of every
    /// encoding a chunk is read by its granules in: a hole the decode read would give another value or a refusal. A span of
    /// a hundred rows reads under a third of the bytes, so that its regions have holes.
    /// </summary>
    [Fact]
    public async Task TheBytesOutsideASpansGranulesAreNeverRead()
    {
        // A writer that stopped choosing one of them for its column would leave it unread here.
        Assert.Subset(_fixture.Contents.Encodings.ToHashSet(), Walked);
        (long Start, int Length)[] spans = [(0, 1), (1, 7), (8_191, 2), (8_192, 100), (12_345, 1_000), (30_000, 20_000), (59_950, 100), (99_999, 1), (77_777, 3)];
        Row[] stored = _fixture.Rows;
        Pool pool = new Pool();
        BlockPool.Watch = pool;
        try
        {
            foreach ((long start, int length) in spans)
            {
                TestSegmentSource source = new TestSegmentSource(_fixture.Bytes) { Ranges = [] };
                using SpanReader reader = SpanReader.Open(source, null, _fixture.Contents)!;
                using RecordBatch batch = await reader.ReadRowsAsync(start, length, null, Ct);
                Row[] read = new Row[batch.RowCount];
                Row.ReadRows(batch.As<Row>(), read);
                Assert.Equal(stored.AsSpan((int)start, length).ToArray(), read);
                if (length == 100)
                {
                    Assert.InRange(source.Ranges!.Sum(static range => range.Length), 1, _fixture.Bytes.Length / 3);
                }
            }

            Assert.NotEmpty(pool.Lengths);
        }
        finally
        {
            BlockPool.Watch = null;
        }
    }

    /// <summary>
    /// A span of all of a chunk's rows but one reads the chunk whole, its granules holding most of its bytes, and takes no
    /// region of its size for the plan it leaves; a span of a few of its rows takes one.
    /// </summary>
    [Fact]
    public async Task AChunkReadWholeTakesNoRegion()
    {
        int field = _fixture.Contents.SchemaType.IndexOfField(nameof(Row.Noise));
        ColumnMarks marks = _fixture.NoiseMarks;
        ArrayBlobReader.BufferLayout(marks.Chunks[0].Tree.Span, out long regionLength);
        Assert.InRange(regionLength, 100_000, int.MaxValue);

        Assert.Equal(1, await RegionsAsync(marks.GranuleRows));
        Assert.Equal(0, await RegionsAsync(_fixture.NoiseChunkRows - 1));

        async Task<int> RegionsAsync(int count)
        {
            await using MemorySegmentSource source = new MemorySegmentSource(_fixture.Bytes);
            using SpanReader reader = SpanReader.Open(source, null, _fixture.Contents)!;
            Pool pool = new Pool();
            BlockPool.Watch = pool;
            try
            {
                using RecordBatch batch = await reader.ReadRowsAsync(0, count, [field], Ct);
                double[] values = new double[batch.RowCount];
                batch.View.Column<double>(0).CopyTo(values);
                Assert.Equal(_fixture.Rows.Take(count).Select(static row => row.Noise), values);
            }
            finally
            {
                BlockPool.Watch = null;
            }

            return pool.Lengths.Count(length => length == regionLength);
        }
    }

    /// <summary>Fills each block with garbage as it is rented, and keeps its length.</summary>
    private sealed class Pool : BlockPool.IBlockWatch
    {
        private readonly Lock _lock = new Lock();

        internal List<int> Lengths { get; } = [];

        void BlockPool.IBlockWatch.Rented(BlockOwner owner)
        {
            owner.WritableSpan.Fill(0xA5);
            lock (_lock)
            {
                Lengths.Add(owner.Length);
            }
        }

        void BlockPool.IBlockWatch.Released(BlockOwner owner)
        {
        }
    }

    /// <summary>An object of 100 000 rows, its bytes and its contents, and what its column of random floats is chunked in.</summary>
    public sealed class Fixture : IAsyncLifetime
    {
        private const int Count = 100_000;

        internal Row[] Rows { get; private set; } = [];

        internal byte[] Bytes { get; private set; } = [];

        internal ObjectContents Contents { get; private set; } = null!;

        internal ColumnMarks NoiseMarks { get; private set; } = null!;

        /// <summary>The rows of the column's first chunk.</summary>
        internal int NoiseChunkRows { get; private set; }

        public async ValueTask InitializeAsync()
        {
            await using MemoryObjectStore store = new MemoryObjectStore();
            await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, new DatasetOptions
            {
                Layout = new DatasetLayout
                {
                    Partition = LayoutValue.Column(nameof(Row.At)).Truncate(CalendarUnit.Day),
                    SortKey = [LayoutValue.Column(nameof(Row.At))],
                    ObjectBytes = 256 << 20,
                    MergeFanout = 4,
                    CalmAfter = null,
                },
                ContentsObjectBytes = 0,
                Write = new VortexWriteOptions { Hints = ImmutableDictionary<string, EncodingHint>.Empty.Add(nameof(Row.Message), EncodingHint.Fsst) },
            }, Ct);
            Rows = Build();
            foreach (Row[] part in (Row[][])[Rows[..(Count / 2)], Rows[(Count / 2)..]])
            {
                await using ObjectDraft draft = dataset.StartObject();
                await draft.Writer.WriteAsync<Row>(part, Ct);
                await dataset.AppendAsync(draft, Ct);
            }

            await dataset.ConsolidateAsync(Ct);
            ObjectEntry entry = (await dataset.ScanBuilder().ObjectsAsync(Ct).SingleAsync(Ct)).Entry;
            Contents = entry.Contents!;
            Bytes = new byte[entry.Bytes];
            await store.ReadAsync(entry.Key, 0, Bytes, null, Ct);
            int field = Contents.SchemaType.IndexOfField(nameof(Row.Noise));
            NoiseMarks = (await dataset.ReadMarksAsync(entry, [field], Ct))[0]!;
            await using ObjectLease lease = await dataset.RentAsync(entry, Ct);
            LayoutNode node = lease.File.LayoutTree.Root.GetChild(field);
            while (node.ChildCount > 0)
            {
                node = node.GetChild(0);
            }

            NoiseChunkRows = checked((int)node.RowCount);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        /// <summary>
        /// A column for each encoding a chunk's granules are read in: packed integers with outliers, scaled and split floats,
        /// text compressed by its symbols and by frames, and of a few values, decimals, nulls, and a shredded variant.
        /// </summary>
        private static Row[] Build()
        {
            Random random = new Random(53);
            DateTime start = new DateTime(2026, 10, 27, 0, 0, 0, DateTimeKind.Utc);
            return [.. Enumerable.Range(0, Count).Select(i => new Row(
                start.AddMilliseconds(i * 53L),
                i % 997 == 0 ? -1_000_000_000_000L - i : random.Next(-120, 121),
                random.Next(100_000) / 100.0,
                random.NextDouble(),
                $"request {random.Next()} of /api/{random.Next(500)}/items took {random.Next(5_000)} ms",
                $"{random.NextInt64():x16}",
                $"svc-{random.Next(40):D2}",
                decimal.Round((decimal)(random.NextDouble() * 20_000) - 10_000m, 2),
                i % 50_000 < 25_000 ? null : random.Next(1_000),
                Variant.Object(
                    ("route", Variant.From($"/api/{random.Next(300)}")),
                    ("status", Variant.From((long)(random.Next(10) == 0 ? 500 : 200))),
                    ("latency", Variant.From(Math.Round(random.NextDouble() * 250, 2))))))];
        }
    }

    [VortexRecord]
    public partial record struct Row(
        DateTime At, long Delta, double Price, double Noise, string Message, string Trace, string Service, decimal Amount, int? Items, Variant Attributes);
}
