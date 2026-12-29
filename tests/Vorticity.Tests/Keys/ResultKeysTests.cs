using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Keys;

/// <summary>
/// A cursor over the keys of a result that its budget does not hold: written to the scratch in key order, it goes where the
/// one that holds them in memory goes, whatever the walk.
/// </summary>
public sealed partial class ResultKeysTests(ResultKeysTests.Entries entries) : IClassFixture<ResultKeysTests.Entries>
{
    private const int Rows = 120_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public Task IntegersWrittenAsideAreWalkedAsThoseHeld() => WalkAsync(static result => result.Keys(e => e.Number));

    [Fact]
    public Task FloatsWrittenAsideAreWalkedAsThoseHeld() => WalkAsync(static result => result.Keys(e => e.Weight));

    [Fact]
    public Task TextsWrittenAsideAreWalkedAsThoseHeld() => WalkAsync(static result => result.Keys(e => e.Text));

    /// <summary>A key a thousand entries hold, over many pages.</summary>
    [Fact]
    public Task KeysOfManyEntriesWrittenAsideAreWalkedAsThoseHeld() => WalkAsync(static result => result.Keys(e => e.Few));

    /// <summary>Texts that share their first two hundred characters, which no short start tells apart.</summary>
    [Fact]
    public Task LongTextsWrittenAsideAreWalkedAsThoseHeld() => WalkAsync(static result => result.Keys(e => e.Long));

    private async Task WalkAsync<TKey>(Func<Scan<Entry>, KeyCursorBuilder<TKey>> keys)
    {
        await using VortexSession large = Session(new QueryMemoryBudget(1L << 30));
        QueryMemoryBudget little = new QueryMemoryBudget(512L << 10);
        await using VortexSession small = Session(little);
        await using VortexFile wide = await large.OpenAsync(entries.Path, cancellationToken: Ct);
        await using VortexFile narrow = await small.OpenAsync(entries.Path, cancellationToken: Ct);
        await using (KeyCursor<TKey> held = await keys(Result(wide)).OpenAsync(Ct))
        await using (KeyCursor<TKey> aside = await keys(Result(narrow)).OpenAsync(Ct))
        {
            // Every entry, forward then back.
            int walked = 0;
            for (bool at = Same(await held.SeekFirstAsync(Ct), await aside.SeekFirstAsync(Ct)); at; at = Same(await held.NextAsync(Ct), await aside.NextAsync(Ct)))
            {
                AreSame(held, aside);
                walked++;
            }

            Assert.True(walked > Rows / 2, $"{walked} entries");
            for (bool at = Same(await held.SeekLastAsync(Ct), await aside.SeekLastAsync(Ct)); at; at = Same(await held.PreviousKeyAsync(Ct), await aside.PreviousKeyAsync(Ct)))
            {
                AreSame(held, aside);
            }

            // Then steps, seeks and ranks as they come.
            Random random = new Random(23);
            for (int step = 0; step < 2_000; step++)
            {
                long rank = random.NextInt64(walked);
                Assert.True(Same(await held.SeekRankAsync(rank, Ct), await aside.SeekRankAsync(rank, Ct)));
                AreSame(held, aside);
                TKey key = held.Key;
                Assert.Equal(await held.CountAtKeyAsync(Ct), await aside.CountAtKeyAsync(Ct));
                Assert.Equal(await held.RankAsync(key, Ct), await aside.RankAsync(key, Ct));
                AreSame(held, aside);
                bool there = (step % 5) switch
                {
                    0 => Same(await held.NextKeyAsync(Ct), await aside.NextKeyAsync(Ct)),
                    1 => Same(await held.PreviousKeyAsync(Ct), await aside.PreviousKeyAsync(Ct)),
                    2 => Same(await held.PreviousAsync(Ct), await aside.PreviousAsync(Ct)),
                    3 => Same(await held.NextAsync(Ct), await aside.NextAsync(Ct)),
                    _ => Same(await held.SeekAsync(key, s_modes[step / 5 % s_modes.Length], Ct), await aside.SeekAsync(key, s_modes[step / 5 % s_modes.Length], Ct)),
                };
                if (there)
                {
                    AreSame(held, aside);
                }
            }
        }

        Assert.True(little.PeakBytes <= little.CeilingBytes + (640 << 10), $"{little.PeakBytes >> 10} KiB held at most under {little.CeilingBytes >> 10}");
        Assert.Equal(0, little.ReservedBytes);
    }

    private static readonly SeekMode[] s_modes = Enum.GetValues<SeekMode>();

    /// <summary>The rows of the file as a result, in one order whatever the budget: what a cursor holds the keys of, whole.</summary>
    private static Scan<Entry> Result(VortexFile file) => file.Scan<Entry>().GroupBy(e => e.Id).OrderBy(g => g.Key)
        .Select(g => (g.Key, g.First().Number, g.First().Weight, g.First().Text, g.First().Long, g.First().Few)).As<Entry>();

    private static bool Same(bool held, bool aside)
    {
        Assert.Equal(held, aside);
        return held;
    }

    private static void AreSame<TKey>(KeyCursor<TKey> held, KeyCursor<TKey> aside)
    {
        Assert.Equal(held.Row, aside.Row);
        Assert.Equal(held.Key, aside.Key);
    }

    private static VortexSession Session(QueryMemoryBudget budget) => VortexSession.Create(options =>
    {
        options.MaxDegreeOfParallelism = 1;
        options.MemoryBudget = budget;
    });

    /// <summary>Rows of keys of each kind in no order, a few null, written once; no column is sorted, so none is grouped as it is read.</summary>
    public sealed class Entries : IAsyncLifetime
    {
        private readonly string _directory = TestScratch.Create("vorticity-keys-");

        internal string Path => System.IO.Path.Combine(_directory, "entries.vortex");

        public async ValueTask InitializeAsync()
        {
            Random random = new Random(5);
            string shared = new string('k', 200);
            Entry[] all = [.. Enumerable.Range(0, Rows).Select(i => new Entry(
                (int)(i * 48_271L % Rows),
                random.Next(10) == 0 ? null : random.NextInt64(-(1L << 40), 1L << 40),
                i % 1_000 == 0 ? double.NaN : (random.NextDouble() - 0.5) * 1e6,
                random.Next(20) == 0 ? "" : $"{random.NextInt64(1L << 40):x}",
                shared + random.Next(50_000),
                random.Next(100)))];
            await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Entry>(Path, new VortexWriteOptions { BlockRows = 4_096, ChunkTargetBytes = 64 << 10 });
            await writer.WriteAsync<Entry>(all, Ct);
            await writer.CompleteAsync(Ct);
        }

        public ValueTask DisposeAsync()
        {
            Refusals.DeleteDirectory(_directory);
            return ValueTask.CompletedTask;
        }
    }

    [VortexRecord]
    public partial record struct Entry(int Id, long? Number, double Weight, string Text, string Long, int Few);
}
