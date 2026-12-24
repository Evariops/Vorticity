// The column sheets a walk reads before its objects, over a store that answers late.
//
// WHAT IS HELD: over a store whose profile prices a request at a latency, the sheets of more than sixteen objects are read at
// once, and as those of an object are answered the next object's are asked, so that a walk of a hundred objects is a few round
// trips; the answer is the one of a store that answers at once, on one lane and on four, a row's read or a group's; and a read
// that fails is the question's failure, with no read left in flight once it is told.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class SheetWindowTests(SheetWindowTests.Fixture fixture) : IClassFixture<SheetWindowTests.Fixture>
{
    private const int Hours = 100;

    private const int RowsPerHour = 600;

    private static readonly DateTimeOffset Start = new(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task TheSheetsOfAWalkAreReadAFewRoundTripsLong(int lanes)
    {
        await using InFlightStore store = new InFlightStore(fixture.Store);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, Options(CostProfile.Remote), Ct);
        DatasetScanCounters metrics = new DatasetScanCounters();
        List<StatusCount> found = await dataset.Scan<Call>().With(new ScanOptions { DegreeOfParallelism = lanes })
            .Where(c => c.Route == "/rare").GroupBy(c => c.Status).Select(g => (g.Key, g.Count())).As<StatusCount>().ToRecordsAsync(Ct).ToListAsync(Ct);
        Assert.Equal([new StatusCount(200, 3)], found);
        Assert.True(store.MostInFlight > 16, $"{store.MostInFlight} reads at once");

        long rows = 0;
        VortexExpr rare = Expr.Eq(Expr.Field("Route"), Expr.Literal(FilterLiteral.From("/rare")));
        await foreach (RecordBatch batch in dataset.ScanBuilder().Where(rare).WithMetrics(metrics).ExecuteAsync(Ct))
        {
            rows += batch.SelectedRows;
        }

        Assert.Equal(3, rows);
        Assert.Equal(Hours - 3, metrics.ObjectsRefutedBySheets);
    }

    [Fact]
    public async Task AFailedReadOfASheetEndsTheWalkWithNoneLeftInFlight()
    {
        await using RefusingStore refusing = new RefusingStore(fixture.Store);
        await using InFlightStore store = new InFlightStore(refusing);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, Options(CostProfile.Remote), Ct);
        refusing.Refused = 20;
        await Assert.ThrowsAnyAsync<Exception>(async () => await dataset.Scan<Call>().Where(c => c.Route == "/rare").CountAsync(Ct));
        Assert.True(await Eventually.HoldsAsync(() => store.InFlight == 0, Ct), "a read of a sheet outlived the question that asked it");
        refusing.Refused = 0;
        Assert.Equal(3, await dataset.Scan<Call>().Where(c => c.Route == "/rare").CountAsync(Ct));
    }

    private static DatasetOptions Options(CostProfile profile) => new DatasetOptions { SheetObjectBytes = 0, CostProfile = profile };

    /// <summary>A store that refuses the read of a data object numbered <see cref="Refused"/>, none when it is 0.</summary>
    private sealed class RefusingStore(IObjectStore inner) : ForwardingStore(inner)
    {
        private int _asked;

        internal int Refused { get; set; }

        public override ValueTask<ObjectRead> ReadAsync(string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken) =>
            Refused > 0 && key.StartsWith("data/", StringComparison.Ordinal) && Interlocked.Increment(ref _asked) == Refused
                ? throw new TimeoutException("The store gives no more.")
                : Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken);
    }

    /// <summary>A hundred hours of calls, each an object that keeps its sheets, three of which hold the route asked, once each.</summary>
    public sealed class Fixture : IAsyncLifetime
    {
        internal MemoryObjectStore Store { get; } = new MemoryObjectStore();

        public async ValueTask InitializeAsync()
        {
            await using VortexDataset dataset = await VortexDataset.CreateAsync(Store, Call.Schema, Options(CostProfile.Memory) with
            {
                ContentsObjectBytes = 0,

                // An object this small would hold its table of contents in its file alone, its sheets with it.
                TableInFileBytes = 0,
                Layout = new DatasetLayout { Partition = LayoutValue.Column(nameof(Call.At)).Truncate(CalendarUnit.Hour), SortKey = [LayoutValue.Column(nameof(Call.At))], Organization = LayoutOrganization.Leveled },
            });
            Random random = new Random(19);
            for (int half = 0; half < 2 * Hours; half++)
            {
                (int part, int hour) = (half / Hours, half % Hours);
                Call[] rows = new Call[RowsPerHour / 2];
                for (int at = 0; at < rows.Length; at++)
                {
                    bool rare = part == 1 && at == 7 && hour is (3 or 50 or 97);
                    rows[at] = new Call(Start.AddHours(hour).AddSeconds((at * 6) + (part * 3)), rare ? "/rare" : $"/{random.Next(300)}", rare ? 200 : random.Next(200, 600), random.NextInt64());
                }

                await using ObjectDraft draft = dataset.StartObject();
                await draft.Writer.WriteAsync<Call>(rows);
                await dataset.AppendAsync(draft);
            }

            while (await dataset.CompactAsync(new CompactionOptions { LevelZeroCeiling = 2 }) is not null)
            {
            }

            int kept = 0;
            await foreach (PositionedObject held in dataset.ScanBuilder().ObjectsAsync(default))
            {
                kept += held.Entry.Contents is { Sheets.Count: > 0 } ? 1 : 0;
            }

            Assert.True(kept == Hours, $"{kept} objects keep sheets");
        }

        public ValueTask DisposeAsync() => Store.DisposeAsync();
    }

    [VortexRecord]
    public partial record struct Call(DateTimeOffset At, string Route, int Status, long Id);

    [VortexRecord]
    public partial record struct StatusCount(int Status, long Count);
}
