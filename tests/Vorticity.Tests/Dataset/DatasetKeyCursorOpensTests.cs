using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.Keys;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Dataset;

/// <summary>
/// The objects a key cursor opens over a level 0 of many objects: a seek, a rank, a seek by rank and a walk from the last key
/// answer as the rows sorted do, and open only the objects whose entries say they may hold the answer, side by side; the
/// objects whose entries say no last key, a float's, are all opened, side by side too.
/// </summary>
public sealed partial class DatasetKeyCursorOpensTests
{
    private const int Objects = 40;
    private const int ObjectRows = 50;

    // The model's keys of the two NaN, where the key's order puts them: the negative before every value, the positive after.
    private const long NegativeNaN = long.MinValue;
    private const long PositiveNaN = long.MaxValue;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A number's key, its last key the greatest value its statistics give.</summary>
    [VortexRecord]
    public partial record struct Number(long Key, int Value);

    /// <summary>A text's key, its last key the entry's own.</summary>
    [VortexRecord]
    public partial record struct Text(string Key, int Value);

    /// <summary>A key that may be null, whose nulls are no entry.</summary>
    [VortexRecord]
    public partial record struct Maybe(long? Key, int Value);

    /// <summary>A float's key, whose statistics leave out its NaN.</summary>
    [VortexRecord]
    public partial record struct Real(double Key, int Value);

    [Fact]
    public Task ANumbersKey() => WalksAsync<Number>(static k => new Number(k, (int)k), static k => FilterLiteral.From(k), few: true);

    [Fact]
    public Task ATextsKey() => WalksAsync<Text>(static k => new Text(Name(k), (int)k), static k => FilterLiteral.From(Name(k)), few: true);

    [Fact]
    public Task AKeyThatMayBeNull() =>
        WalksAsync<Maybe>(static k => new Maybe(Null(k), (int)k), static k => FilterLiteral.From(k), few: true, Null);

    [Fact]
    public Task AFloatsKey() =>
        WalksAsync<Real>(static k => new Real(Of(Signed(k)), (int)k), static k => FilterLiteral.From(Of(k)), few: false, static k => Signed(k));

    private static long? Null(long row) => row % 7 == 3 ? null : row;

    /// <summary>The model's key of a row of floats: one in eleven a NaN of either sign.</summary>
    private static long Signed(long row) => (row % 11) switch { 5 => PositiveNaN, 8 => NegativeNaN, _ => row };

    private static double Of(long key) => key switch
    {
        NegativeNaN => BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8_0000_0000_0000)),
        PositiveNaN => BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0000),
        _ => key,
    };

    /// <summary>
    /// Forty objects at level 0, each over twice the keys its neighbour starts past, some rows of one in five deleted: every
    /// answer is the model's, and few of the objects are open after it when their entries say their last keys.
    /// </summary>
    private static async Task WalksAsync<T>(Func<long, T> row, Func<long, FilterLiteral> literal, bool few, Func<long, long?>? entry = null)
        where T : struct, IVortexRecord<T>
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        DatasetOptions options = Options();
        List<long> keys = [];
        await using (VortexDataset written = await VortexDataset.CreateAsync(store, T.Schema, options, Ct))
        {
            for (int o = 0; o < Objects; o++)
            {
                await using ObjectDraft draft = written.StartObject();
                long[] held = [.. Enumerable.Range(0, ObjectRows).Select(i => (o * (long)ObjectRows) + (2 * i))];
                await draft.Writer.WriteAsync<T>(held.Select(row).ToArray(), Ct);
                await written.AppendAsync(draft, Ct);
                keys.AddRange(held);
            }

            // Rows of one object in five marked deleted, its first and its last among them: its bounds stay as they were.
            await written.DeleteAsync(Expr.In(Expr.Field("Value"), [.. Deleted().Select(static k => FilterLiteral.From((int)k))]), Ct);
        }

        HashSet<long> deleted = [.. Deleted()];
        keys.RemoveAll(deleted.Contains);

        // A key that is null is no entry; a float's NaN is one.
        List<long> sorted = [.. keys.Select(k => entry is null ? k : entry(k)).OfType<long>().Order()];
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, options, Ct);
        Assert.Equal(Objects, dataset.Levels[0].Entries);
        int most = few ? 8 : Objects;
        foreach (long sought in (long[])[-1, 0, 1, 49, 777, 1_001, 1_998, 2_048, 5_000])
        {
            foreach (SeekMode mode in (SeekMode[])[SeekMode.AtOrAfter, SeekMode.After, SeekMode.AtOrBefore, SeekMode.Before, SeekMode.Exact])
            {
                await using DatasetKeyCursor cursor = await DatasetKeyCursor.OpenAsync(dataset, Ct);
                int at = mode switch
                {
                    SeekMode.AtOrAfter => sorted.FindIndex(k => k >= sought),
                    SeekMode.After => sorted.FindIndex(k => k > sought),
                    SeekMode.AtOrBefore => sorted.FindLastIndex(k => k <= sought),
                    SeekMode.Before => sorted.FindLastIndex(k => k < sought),
                    _ => sorted.IndexOf(sought),
                };
                bool found = await cursor.SeekAsync(literal(sought), mode, Ct);
                Assert.True(found == at >= 0, $"{mode} {sought} found {(found ? "an entry" : "nothing")}");
                if (at < 0)
                {
                    continue;
                }

                AssertKey(sorted[at], cursor);
                Assert.True(cursor.Cursors <= most, $"{mode} {sought} opened {cursor.Cursors} objects");
                Assert.Equal(sorted.Count(k => k == sorted[at]), await cursor.CountAtKeyAsync(Ct));

                // On from there, then back past it: the walk turns, over the objects it left closed.
                for (int step = 1; step <= 60 && at + step < sorted.Count; step++)
                {
                    Assert.True(await cursor.NextAsync(Ct));
                    AssertKey(sorted[at + step], cursor);
                }

                Assert.True(await cursor.SeekAsync(literal(sorted[at]), SeekMode.AtOrBefore, Ct));
                int last = sorted.LastIndexOf(sorted[at]);
                for (int step = 1; step <= 60 && last - step >= 0; step++)
                {
                    Assert.True(await cursor.PreviousAsync(Ct));
                    AssertKey(sorted[last - step], cursor);
                }
            }

            await using DatasetKeyCursor ranked = await DatasetKeyCursor.OpenAsync(dataset, Ct);
            Assert.Equal(sorted.Count(k => k < sought), await ranked.RankAsync(literal(sought), Ct));
            Assert.True(ranked.Cursors <= (entry is null ? 3 : Objects), $"the rank of {sought} opened {ranked.Cursors} objects");
        }

        foreach (int rank in (int[])[0, 1, 41, 500, 1_000, sorted.Count - 1])
        {
            await using DatasetKeyCursor cursor = await DatasetKeyCursor.OpenAsync(dataset, Ct);
            Assert.True(await cursor.SelectAsync(rank, Ct));
            AssertKey(sorted[rank], cursor);
            Assert.True(cursor.Cursors <= (entry is null ? 5 : Objects), $"the entry of rank {rank} opened {cursor.Cursors} objects");
            for (int step = 1; step <= 60 && rank + step < sorted.Count; step++)
            {
                Assert.True(await cursor.NextAsync(Ct));
                AssertKey(sorted[rank + step], cursor);
            }

            for (int step = 1; step <= 90 && Math.Min(rank + 60, sorted.Count - 1) - step >= 0; step++)
            {
                Assert.True(await cursor.PreviousAsync(Ct));
                AssertKey(sorted[Math.Min(rank + 60, sorted.Count - 1) - step], cursor);
            }
        }

        if (few)
        {
            await using DatasetKeyCursor down = await DatasetKeyCursor.OpenAsync(dataset, Ct);
            Assert.True(await down.SeekLastAsync(Ct));
            Assert.True(down.Cursors <= 3, $"the last key opened {down.Cursors} objects");
            for (int i = sorted.Count - 1; i >= 0; i--)
            {
                AssertKey(sorted[i], down);
                Assert.Equal(i > 0, await down.PreviousAsync(Ct));
            }

            Assert.Equal(Objects, down.Cursors);
        }

        void AssertKey(long key, DatasetKeyCursor cursor) =>
            Assert.True(KeyCursor.Compare(literal(key), cursor.Key) == 0, $"the walk is on another key than {key}");
    }

    /// <summary>The objects a seek must open are asked for in one round: every object of level 0, for a key their entries do not bound.</summary>
    [Fact]
    public async Task TheObjectsASeekOpensAreOpenedInOneRound()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        DatasetOptions options = Options();
        const int Held = 12;
        await using (VortexDataset written = await VortexDataset.CreateAsync(store, Real.Schema, options, Ct))
        {
            for (int o = 0; o < Held; o++)
            {
                await using ObjectDraft draft = written.StartObject();
                await draft.Writer.WriteAsync<Real>(Enumerable.Range(0, ObjectRows).Select(i => new Real(i, o)).ToArray(), Ct);
                await written.AppendAsync(draft, Ct);
            }
        }

        await using RoundStore rounds = new RoundStore(store);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(rounds, options, Ct);
        await dataset.Snapshot.ReadRootsAsync(Ct);
        rounds.Holding = true;
        await using DatasetKeyCursor cursor = await DatasetKeyCursor.OpenAsync(dataset, Ct);
        Assert.True(await rounds.RoundsAsync(() => cursor.SeekAsync(FilterLiteral.From(17d), SeekMode.AtOrAfter, Ct).AsTask(), [Held], Ct));
        Assert.Equal(17d, cursor.Key.FloatValue);
        Assert.Equal(Held, await cursor.CountAtKeyAsync(Ct));
        rounds.Holding = false;
    }

    /// <summary>A round of a selection by rank bounds its entry in every object at once, and the objects a key past them brings in join at once.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheObjectsOfARankAreReadInOneRound(bool joining)
    {
        const int Held = 8;
        const int HeldRows = 4_000;
        await using MemoryObjectStore store = new MemoryObjectStore();
        DatasetOptions options = Options() with { Write = new VortexWriteOptions { RowBlockSize = 1_000, DataBlockTargetBytes = 1 } };
        Random random = new Random(7);
        List<long> keys = [];
        await using (VortexDataset written = await VortexDataset.CreateAsync(store, Wide.Schema, options, Ct))
        {
            byte[] text = new byte[150];
            for (int o = 0; o < Held; o++)
            {
                // The objects' keys interleave; their texts keep the zones of keys out of what an open reads.
                await using ObjectDraft draft = written.StartObject();
                Wide[] rows = new Wide[HeldRows];
                for (int i = 0; i < HeldRows; i++)
                {
                    random.NextBytes(text);
                    rows[i] = new Wide((i * 100L) + random.Next(100), Convert.ToBase64String(text));
                    keys.Add(rows[i].Key);
                }

                await draft.Writer.WriteAsync<Wide>(rows, Ct);
                await written.AppendAsync(draft, Ct);
            }
        }

        keys.Sort();
        await using RoundStore rounds = new RoundStore(store);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(rounds, options, Ct);
        await dataset.Snapshot.ReadRootsAsync(Ct);
        await using DatasetKeyCursor cursor = await DatasetKeyCursor.OpenAsync(dataset, Ct);

        // A selection starts with the objects whose rows pass the rank: all of them, or one, which the seven others join.
        int rank = joining ? 1_500 : ((Held - 1) * HeldRows) + 500;
        int[] sizes = joining ? [1, 1, 7, 7] : [Held, 1, Held - 1];
        Assert.True(await rounds.RoundsAsync(() => cursor.SeekRankAsync(rank, Ct).AsTask(), sizes, Ct));
        Assert.Equal(keys[rank], cursor.Key.SignedValue);
    }

    /// <summary>A number's key beside a text wide enough to fill the end of the object, which an open reads.</summary>
    [VortexRecord]
    public partial record struct Wide(long Key, string Text);

    private static string Name(long key) => FormattableString.Invariant($"key {key:D6}");

    private static IEnumerable<long> Deleted()
    {
        for (int o = 0; o < Objects; o += 5)
        {
            for (int i = 0; i < ObjectRows; i += 7)
            {
                yield return (o * (long)ObjectRows) + (2 * i);
            }
        }
    }

    private static DatasetOptions Options() => new DatasetOptions
    {
        Layout = new DatasetLayout { SortKey = [LayoutValue.Column("Key")], Organization = LayoutOrganization.Leveled, CalmAfter = null },
    };
}
