// A cursor that walks far reads ahead of its place where a read is a round trip: it gives what it gives over a file held
// in memory, turned about, sought again or stepped by keys at any point, in rounds whose number grows with the logarithm
// of its length.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.File;
using Vorticity.Indexes;
using Vorticity.Keys;
using Vorticity.RowEncoding;
using Vorticity.Scanning;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Keys;

public sealed partial class KeysReadTogetherTests
{
    [Theory]
    [MemberData(nameof(Columns))]
    public async Task AWalkThatTurnsAndSeeksGivesTheEntriesInOrder(string column)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        bool indexed = column is nameof(Row.Code) or nameof(Row.Tag);
        Func<Row, IComparable?> value = ValueOf(column);

        // Entries of one key lie by row; a sorted column's are its rows.
        (IComparable Key, long Row)[] entries = [.. All.Select((r, i) => (Key: value(r)!, Row: (long)i)).Where(e => e.Key is not null)];
        if (indexed)
        {
            Array.Sort(entries, (a, b) => Sign(a.Key, b.Key) is var order && order != 0 ? order : a.Row.CompareTo(b.Row));
        }

        Random random = new Random(97);
        foreach (FenceShape fences in indexed ? [Inline, new FenceShape(InlineFences: 2, PageBytes: 512)] : (FenceShape[])[Inline])
        {
            foreach (long kept in indexed ? [0L, 20_000L, VortexReadOptions.DefaultIndexCacheBytes] : (long[])[0L])
            {
                await using VortexFile file = await OpenAsync(await PathAsync(fences, indexed), kept, rounds: null);
                await using KeyCursor cursor = await file.Keys(column).OpenAsync(ct);
                await WalkAboutAsync(cursor, entries, random, ct);
            }
        }
    }

    /// <summary>
    /// The entries of a tuple whose rows lie in its order, as a dataset's object holds them, read a granule at a time and, by a
    /// walk, as many as it has walked.
    /// </summary>
    [Fact]
    public async Task AWalkOfTuplesGivesTheRowsInOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using Rounds<int> rounds = new Rounds<int>();
        await using VortexFile file = await OpenAsync(await PathAsync(FenceShape.Default, appended: false), 0, rounds);
        (IComparable Key, long Row)[] entries = [.. All.Select((r, i) => ((IComparable)FormattableString.Invariant($"{r.Day:D4}{r.Name}"), (long)i))];
        await using (KeyCursor cursor = new KeyCursor(new SortedColumnWalker(await TuplesAsync(file, ct))))
        {
            await WalkAboutAsync(cursor, entries, new Random(98), ct);
        }

        // A granule, the next, then two, four, up to the ninety-fourth.
        await using (KeyCursor cursor = new KeyCursor(new SortedColumnWalker(await TuplesAsync(file, ct))))
        {
            Assert.Equal(Rows, await rounds.RoundsAsync(() => WalkAsync(cursor, up: true, ct), [1, 1, 1, 1, 1, 1, 1, 1], ct));
        }
    }

    /// <summary>The bounds of a tuple are its rows' whatever granules a walk before left loaded, a sparse index of their tuples' first byte, one for all, telling none.</summary>
    [Fact]
    public async Task ABoundAfterAWalkIsThatOfItsRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using VortexFile file = await OpenAsync(await PathAsync(FenceShape.Default, appended: false), 0, rounds: null);
        await using SortedColumnWalker sought = new SortedColumnWalker(await TuplesAsync(file, ct));
        await using ObjectKeyEntries walked = await TuplesAsync(file, ct, told: 1);
        Random random = new Random(12);
        for (int walk = 0; walk < 200; walk++)
        {
            // Across a number of granules, up or down: the last load is of several.
            int from = random.Next(Rows - (20 * Block));
            bool up = walk % 2 == 0;
            for (int granule = 0; granule < 20; granule++)
            {
                await walked.EnsureEntryAsync(from + ((up ? granule : 19 - granule) * Block), ct);
            }

            // A tuple of the rows walked, five of them equal, or of any others.
            int row = walk % 3 == 0 ? random.Next(Rows) : from + random.Next(20 * Block);
            Assert.True(await sought.SeekRankAsync(row, ct));
            bool Same(int other) => All[other].Day == All[row].Day && All[other].Name == All[row].Name;
            int first = row;
            int past = row + 1;
            while (first > 0 && Same(first - 1))
            {
                first--;
            }

            while (past < Rows && Same(past))
            {
                past++;
            }

            bool strict = random.Next(2) == 0;
            Assert.Equal(strict ? past : first, await walked.BoundOfAsync(sought, strict, ct));
        }
    }

    /// <summary>The tuples of the days and the names, a granule a zone, with the sparse index of the first <paramref name="told"/> bytes of each one's first.</summary>
    private static async Task<ObjectKeyEntries> TuplesAsync(VortexFile file, CancellationToken cancellationToken, int told = int.MaxValue)
    {
        string[] paths = [nameof(Row.Day), nameof(Row.Name)];
        SortKey tuple = SortKey.OfColumns(file.DType, paths, descending: false);
        List<byte[]> firsts = [];
        byte[] last = [];
        long rows = 0;
        await foreach (RecordBatch batch in file.ScanBuilder().Project(paths).ExecuteAsync().WithCancellation(cancellationToken))
        {
            using RowKeys keys = tuple.Encode(batch);
            for (int row = 0; row < batch.RowCount; row++, rows++)
            {
                if (rows % Block == 0)
                {
                    firsts.Add(Led(keys.Row(row)));
                }
            }

            last = Led(keys.Row(batch.RowCount - 1));
        }

        GranuleKeys index = GranuleKeys.From(GranuleKeys.Build(Block, Rows, told == int.MaxValue ? 2 : 1, firsts, last, firsts.Count).Table)!;
        return new ObjectKeyEntries(file, paths, index);

        byte[] Led(ReadOnlySpan<byte> key) => key[..Math.Min(told, key.Length)].ToArray();
    }

    /// <summary>
    /// Walks <paramref name="cursor"/> from its ends and from ranks drawn, by entries and by keys, up and down in turn, against
    /// <paramref name="entries"/>, which come in its order.
    /// </summary>
    private static async Task WalkAboutAsync(KeyCursor cursor, (IComparable Key, long Row)[] entries, Random random, CancellationToken cancellationToken)
    {
        Assert.Equal(entries.Length, cursor.EntryCount);
        for (int walk = 0; walk < 12; walk++)
        {
            int at = walk switch { 0 => 0, 1 => entries.Length - 1, _ => random.Next(entries.Length) };
            Assert.True(await (walk switch
            {
                0 => cursor.SeekFirstAsync(cancellationToken),
                1 => cursor.SeekLastAsync(cancellationToken),
                _ => cursor.SeekRankAsync(at, cancellationToken),
            }));
            for (int leg = 0; leg < 5 && at >= 0 && at < entries.Length; leg++)
            {
                bool up = random.Next(2) == 0;
                bool byKey = random.Next(3) == 0;
                for (int steps = random.Next(leg % 2 == 0 ? 9_000 : 300); steps >= 0 && at >= 0 && at < entries.Length; steps--)
                {
                    Assert.Equal(entries[at].Row, cursor.Row);
                    int next = up ? at + 1 : at - 1;
                    while (byKey && next >= 0 && next < entries.Length && Same(entries[next].Key, entries[at].Key))
                    {
                        next += up ? 1 : -1;
                    }

                    at = next;
                    bool more = await (byKey
                        ? up ? cursor.NextKeyAsync(cancellationToken) : cursor.PreviousKeyAsync(cancellationToken)
                        : up ? cursor.NextAsync(cancellationToken) : cursor.PreviousAsync(cancellationToken));
                    Assert.Equal(at >= 0 && at < entries.Length, more);
                }
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWalkWaitsForRoundsThatDouble(bool up)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using Rounds<int> rounds = new Rounds<int>();

        // The ninety-four zones: the one sought and the next alone, then two, four, up to thirty-two and the thirty left.
        await using VortexFile sorted = await OpenAsync(await PathAsync(FenceShape.Default, appended: false), 0, rounds);
        Assert.Equal(Rows, await rounds.RoundsAsync(() => WalkAsync(sorted, nameof(Row.Id), up, ct), [1, 1, 1, 1, 1, 1, 1, 1], ct));

        // The first segment of each run, then as many as those, and so on to the last.
        await using VortexFile runs = await OpenAsync(await PathAsync(Inline, appended: true), 0, rounds);
        Assert.Equal(Rows, await rounds.RoundsAsync(() => WalkAsync(runs, nameof(Row.Code), up, ct), [4, 1, 1, 1, 1, 1, 1, 1], ct));
    }

    [Fact]
    public async Task ABoundBetweenTwoZonesReadsNeither()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using Rounds<int> rounds = new Rounds<int>();
        string path = await PathAsync(FenceShape.Default, appended: false);
        await using VortexFile file = await OpenAsync(path, 0, rounds);
        await using VortexFile verified = await OpenAsync(path, 0, rounds, verify: true);
        foreach (int zone in (int[])[1, 7, 50])
        {
            long least = All[zone * Block].Id;
            foreach ((long key, bool upper, bool told) in ((long, bool, bool)[])[(least - 1, false, true), (least - 1, true, true), (least, false, true), (least, true, false)])
            {
                long expected = (zone * Block) + (key == least && upper ? 1 : 0);
                await using KeyCursor cursor = await file.Keys(nameof(Row.Id)).OpenAsync(ct);
                Assert.Equal(expected, await rounds.RoundsAsync(() => RankAsync(cursor, key, upper, ct), told ? [] : [1], ct));

                // What a read checks, a bound the zones tell would leave unchecked.
                await using KeyCursor checking = await verified.Keys(nameof(Row.Id)).OpenAsync(ct);
                Assert.Equal(expected, await rounds.RoundsAsync(() => RankAsync(checking, key, upper, ct), [1], ct));
            }
        }

        // Past the last key.
        await using KeyCursor last = await file.Keys(nameof(Row.Id)).OpenAsync(ct);
        Assert.Equal(Rows, await rounds.RoundsAsync(() => RankAsync(last, long.MaxValue, upper: true, ct), [], ct));
    }

    /// <summary>The entries below a key, or at or below it.</summary>
    private static Task<long> RankAsync(KeyCursor cursor, long key, bool upper, CancellationToken cancellationToken) =>
        (upper ? cursor.UpperRankAsync(FilterLiteral.From(key), cancellationToken) : cursor.RankAsync(FilterLiteral.From(key), cancellationToken)).AsTask();

    private static async Task<int> WalkAsync(VortexFile file, string column, bool up, CancellationToken cancellationToken)
    {
        await using KeyCursor cursor = await file.Keys(column).OpenAsync(cancellationToken);
        return await WalkAsync(cursor, up, cancellationToken);
    }

    private static async Task<int> WalkAsync(KeyCursor cursor, bool up, CancellationToken cancellationToken)
    {
        int entries = 0;
        for (bool more = await (up ? cursor.SeekFirstAsync(cancellationToken) : cursor.SeekLastAsync(cancellationToken));
            more;
            more = await (up ? cursor.NextAsync(cancellationToken) : cursor.PreviousAsync(cancellationToken)))
        {
            entries++;
        }

        return entries;
    }
}
