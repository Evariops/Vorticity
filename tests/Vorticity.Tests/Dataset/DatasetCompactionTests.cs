// The dataset's compaction, held to two acceptances: the levels' invariant after every compaction
// step of a randomised append stream, and a compaction reading level 0 through its runs producing
// the same object as one reading inputs sorted beforehand.
//
// THE DATA IS THE ONE THAT BREAKS A LAZY MERGE, deliberately the same shape as the clustering
// tests': the objects' key ranges INTERLEAVE (object i holds the keys congruent to i modulo four),
// they are appended OUT OF ORDER, and the keys inside one object are SHUFFLED. A compaction that
// concatenated its inputs instead of merging them would be caught on the second key; one that read
// its inputs in file order instead of through their runs would be caught on the first.
//
// AND THE ORACLE IS ALWAYS THE SAME ROWS WRITTEN ANOTHER WAY, never a number typed into the test: a
// dataset compacted from four interleaved objects is compared against one file written from the
// same rows already sorted, which is the second acceptance read literally.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Columns;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Keys;
using Vorticity.Scanning;
using Vorticity.Tests.Scan;
using Vorticity.Types;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class DatasetCompactionTests
{
    private const int Objects = 4;
    private const int PerObject = 250;
    private const int Rows = Objects * PerObject;

    [Fact]
    public async Task ACompactionKeepsNothingItReadsInTheSegmentCacheAQuestionKeepsWhatItReads()
    {
        // A merge reads each of its inputs once: kept, they would push out of the cache what questions read again. A store
        // on files, whose reads the session wraps, where a store in memory hands out its bytes; objects past the 64 KiB an
        // open reads from the end, whose segments the open serves and no cache keeps.
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        SegmentCache cache = new SegmentCache(64L << 20);
        await using VortexSession session = VortexSession.Create(o => o.SegmentCache = cache);
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vorticity-job-cache-" + Guid.NewGuid().ToString("N"));
        const int Appended = 40_000;
        try
        {
            await using FileObjectStore store = new FileObjectStore(root);
            await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered() with { Session = session }, ct);
            Random random = new Random(41);
            for (int append = 0; append < 4; append++)
            {
                await dataset.AppendAsync(Of(types, schema, [.. Enumerable.Range(0, Appended).Select(_ => random.NextInt64(1L << 52))]), ct);
            }

            long before = cache.HeldBytes;
            Assert.IsType<CompactionResult>(await dataset.CompactAsync(Options(target: 1 << 20), ct));
            Assert.Equal(before, cache.HeldBytes);

            Assert.Equal(4 * Appended, (await RowsAsync(dataset.ScanBuilder())).Count);
            Assert.True(cache.HeldBytes > before, $"a question kept {cache.HeldBytes - before} bytes");
        }
        finally
        {
            if (System.IO.Directory.Exists(root))
            {
                System.IO.Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ACompactionOfLevelZeroProducesTheObjectASortedInputWouldHave()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A compaction of level 0 produces the same object as one reading inputs sorted beforehand.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered(), ct);
        foreach (int residue in (int[])[3, 1, 0, 2])
        {
            await dataset.AppendAsync(Batches(types, schema, residue), ct);
        }

        // An append comes in any order and is written sorted by the key, which keeps no run of it.
        Assert.False(await HasRunAsync(store, (await ObjectsAsync(dataset))[0], ct), "an append is written in key order, and keeps no run");

        CompactionOptions options = Options(target: 1 << 20);
        CompactionPlan plan = await dataset.PlanCompactionAsync(options, ct);
        Assert.Equal(CompactionTrigger.LevelZeroCeiling, plan.Job!.Trigger);
        Assert.Equal(CompactionStyle.Leveled, plan.Style);
        Assert.Equal(Objects, plan.Job.Inputs.Count);
        Assert.Equal(Rows, plan.Job.Rows);

        CompactionResult result = Assert.IsType<CompactionResult>(await dataset.CompactAsync(options, ct));
        Assert.Equal(OperationOutcome.Applied, result.Outcome);
        Assert.Equal(Objects, result.ObjectsIn);
        Assert.Equal(1, result.ObjectsOut);
        Assert.Equal(Rows, result.Rows);
        Assert.Equal(0, dataset.Levels[0].Entries);
        Assert.Equal(1, dataset.Levels[1].Entries);
        Assert.Equal(Rows, dataset.RowCount);

        // The oracle: the same rows, sorted before they were written, in one file.
        byte[] sorted = await SortedFileAsync(types, schema);
        await using MemorySegmentSource source = new MemorySegmentSource(sorted);
        await using VortexFile file = await VortexFile.OpenAsync(source, new VortexOpenOptions(), ct);

        List<(long Key, double Measure)> expected = await RowsAsync(file.ScanBuilder());
        List<(long Key, double Measure)> produced = await RowsAsync(dataset.ScanBuilder());
        Assert.Equal(expected, produced);

        // And the output says what it is: a sorted key column, which is what lets a lookup inside it
        // be a seek without reading the run at all.
        ObjectEntry compacted = Assert.Single(await ObjectsAsync(dataset));
        await using ObjectStoreSource bytes = new ObjectStoreSource(store, compacted.Key);
        await using VortexFile output = await VortexFile.OpenAsync(bytes, new VortexOpenOptions(), ct);
        Assert.True(IsSorted(output, "key"), "a merge writes its output sorted by construction (§5.3)");

        // On a key of integers that holds no null, the sorted column is the key source a cursor
        // takes before any run, so the output carries none.
        Assert.False(await HasRunAsync(store, compacted, ct), "an object written in key order carries no run on an integer key (§5.3)");
        await using (KeyCursor cursor = Assert.IsType<KeyCursor>(await output.Keys("key").OpenAsync(ct)))
        {
            Assert.True(await cursor.SeekFirstAsync(ct));
            Assert.Equal(0, cursor.Key.SignedValue);
        }

        Console.Out.Write(FormattableString.Invariant(
            $"DATASET COMPACTION: {result.ObjectsIn} interleaved objects of level 0 merged into {result.ObjectsOut} sorted object at level 1, {result.Rows} rows, {result.BytesIn} bytes read and {result.BytesOut} written.\n"));
    }

    [Fact]
    public async Task TheInvariantHoldsAfterEveryStepOfARandomisedAppendStream()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // The stream appends a random number of rows at a random offset, and compaction is run to
        // exhaustion at random moments — so level 0 is sometimes over its ceiling and sometimes
        // empty, and the invariant is checked after every single step.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered(objectBytes: 2 << 10), ct);

        // A small target and a small cap on an object, the layout's, so the merges roll into several objects per
        // level wherever level 0 lands, a fan-out of three so the levels go over their size and the
        // second trigger fires too, and a ceiling of two so level 0 is over its bound most of the time.
        CompactionOptions options = Options(target: 1 << 10) with { Fanout = 3 };
        Random random = new Random(0x5A1AD);
        List<long> appended = [];
        int compactions = 0;
        for (int round = 0; round < 24; round++)
        {
            int count = 40 + random.Next(120);
            long from = random.Next(2_000);
            await dataset.AppendAsync(Shuffled(types, schema, from, count, random.Next()), ct);
            for (int i = 0; i < count; i++)
            {
                appended.Add(from + i);
            }

            if (random.Next(2) != 0)
            {
                continue;
            }

            while (await dataset.CompactAsync(options, ct) is { } step)
            {
                compactions++;
                Assert.Equal(OperationOutcome.Applied, step.Outcome);
                await AssertInvariantAsync(dataset, options, appended);
            }
        }

        while (await dataset.CompactAsync(options, ct) is { } last)
        {
            compactions++;
            Assert.Equal(OperationOutcome.Applied, last.Outcome);
            await AssertInvariantAsync(dataset, options, appended);
        }

        // Drained: level 0's ceiling holds, and the lag it would have reported is gone.
        Assert.True(dataset.Levels[0].Entries <= options.LevelZeroCeiling);
        Assert.Equal(0, dataset.Lag);
        Assert.True(compactions >= 10, $"the stream must exercise compaction; it ran {compactions} time(s)");
        Assert.True(dataset.Levels.Count >= 3, "the second trigger must have reached a third level");

        Console.Out.Write(FormattableString.Invariant(
            $"DATASET COMPACTION STREAM: {compactions} compaction(s) over {appended.Count} appended rows left {dataset.ObjectCount} object(s) across {dataset.Levels.Count} level(s), lag 0.\n"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheWriteAmplificationIsMeasuredOverAStreamThatReachesSeveralLevels(bool leveled)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // The price of each style: leveled rewrites a row about F/2 times per level it crosses,
        // tiered about once. Measured in ROWS, which is what the sentence counts: the rows every
        // compaction rewrote, over the rows appended, with compaction drained after every append —
        // the steady state of a dataset whose compactor keeps up.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(
            store, schema, leveled ? Clustered() : Unclustered(), ct);

        const int fanout = 4;
        CompactionOptions options = Options(target: 2 << 10) with { Fanout = fanout };
        Random random = new Random(0xA3F1);
        long appended = 0;
        long rewritten = 0;
        long bytesIn = 0;
        long bytesOut = 0;
        for (int round = 0; round < 64; round++)
        {
            int count = 50 + random.Next(100);
            await dataset.AppendAsync(Shuffled(types, schema, random.Next(1_000_000), count, random.Next()), ct);
            appended += count;
            while (await dataset.CompactAsync(options, ct) is { } step)
            {
                Assert.Equal(OperationOutcome.Applied, step.Outcome);
                rewritten += step.Rows;
                bytesIn += step.BytesIn;
                bytesOut += step.BytesOut;
            }
        }

        int levels = dataset.Levels.Count;
        double amplification = (double)rewritten / appended;
        Console.Out.Write(FormattableString.Invariant(
            $"DATASET WRITE AMPLIFICATION ({(leveled ? "leveled" : "tiered")}, F = {fanout}): {rewritten} rows rewritten for {appended} appended, {amplification:F2}x over {levels} level(s); {bytesIn} bytes read, {bytesOut} written.\n"));

        Assert.True(levels >= 3, $"the stream must cross at least two levels; it reached {levels}");
        Assert.Equal(appended, dataset.RowCount);
        Assert.True(amplification >= 1.0, "every row but level 0's few has been rewritten at least once");

        // The bounds are the design's, not chosen: a tiered crossing rewrites a row exactly once,
        // so no row is rewritten more often than there are levels above level 0; a leveled crossing
        // rewrites the level's overlapping objects, F/2 on average (the spec's number) and at most
        // F + 1 times the rows that arrived.
        int crossings = levels - 1;
        Assert.True(
            leveled ? amplification <= (fanout + 1) * crossings : amplification <= crossings,
            $"{amplification:F2}x over {crossings} crossing(s) exceeds what the policy can rewrite");
    }

    [Fact]
    public async Task KeysThatArriveInOrderAreMovedUpRatherThanRewritten()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A clustering key whose values arrive in order, as when time leads it: no object overlaps
        // another anywhere, and past level 0 each crossing moves the object rather than rewriting it.
        // Every row is then rewritten once, by the merge that takes it out of level 0, and never again.
        // The same stream without the moves, in the same process, is the reference.
        Decoders.EnsureRegistered();
        (long appended, long left, long rows, long bytes, long moved, int levels, _) = await InOrderStreamAsync(trivialMoves: true, ct, neighbours: false);
        (_, _, long rowsWithout, long bytesWithout, long movedWithout, int levelsWithout, _) = await InOrderStreamAsync(trivialMoves: false, ct, neighbours: false);

        Console.Out.Write(FormattableString.Invariant(
            $"DATASET TRIVIAL MOVES, keys in order: {appended} rows appended over {levels} levels; with the moves {rows} rows and {bytes} bytes rewritten, {moved} objects moved; without, {rowsWithout} rows and {bytesWithout} bytes rewritten ({(double)bytesWithout / bytes:F2}x).\n"));
        Assert.Equal(levelsWithout, levels);
        Assert.True(levels >= 4, $"the stream must cross three levels; it reached {levels}");
        Assert.Equal(0, movedWithout);
        Assert.True(moved > 0);
        Assert.Equal(appended - left, rows);
        Assert.True(rowsWithout > 2 * rows, $"{rowsWithout} rows rewritten without the moves, {rows} with them");
        Assert.True(bytes < bytesWithout);
    }

    [Fact]
    public async Task KeysThatArriveInOrderGrowTheirObjectsAsSmallNeighboursMerge()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Moved up whole, the objects keys in order make stay the size they left level 0 at, whatever the
        // level's target. Merged F at a time as neighbours of one size at a level's end, they grow until
        // they are within F of the target: a row is rewritten by the merge out of level 0, then once a
        // size class, a carry each time F objects of a class make one of the class above. With F = 3
        // here, objects of level 4 grow from 6 KB to 23 KB, and the dataset holds half as many.
        Decoders.EnsureRegistered();
        (long appended, long left, long rows, _, _, int levels, long objects) = await InOrderStreamAsync(trivialMoves: true, ct, neighbours: true);
        (_, _, long rowsAlone, _, _, _, long objectsAlone) = await InOrderStreamAsync(trivialMoves: true, ct, neighbours: false);

        Console.Out.Write(FormattableString.Invariant(
            $"DATASET NEIGHBOURS, keys in order: {appended} rows appended over {levels} levels; with the merges {objects} objects above level 0 and {rows} rows rewritten, without {objectsAlone} objects and {rowsAlone} rows.\n"));
        Assert.True(objects * 2 <= objectsAlone, $"{objects} objects above level 0 with the merges, {objectsAlone} without");
        Assert.Equal(appended - left, rowsAlone);
        Assert.InRange(rows, rowsAlone + 1, rowsAlone * (levels + 1));
    }

    [Fact]
    public async Task KeysThatArriveInOrderLeaveEachLevelABandThatNoMergeOfNeighboursSpans()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A level that gives up its first object when that one moves up whole keeps the band of keys in
        // order: every job out of a level above 0 is a move, and the stream checks each one before it
        // runs. The largest object scatters the bands, since objects of one size class differ by a few
        // bytes; a merge of the neighbours at a level's end then stops where an object of another level
        // sits between them, which the stream checks of every merge, rather than write one that every
        // later move into its range rewrites (5.9 rewrites a row instead of 2.2 on the lifecycle bench).
        Decoders.EnsureRegistered();
        (long appended, _, long rows, _, _, _, long objects) = await InOrderStreamAsync(trivialMoves: true, ct, neighbours: true, varied: true);
        (_, _, long rowsLargest, _, _, _, long objectsLargest) = await InOrderStreamAsync(
            trivialMoves: true, ct, neighbours: true, CompactionPick.Largest, varied: true);

        Console.Out.Write(FormattableString.Invariant(
            $"DATASET BANDS, keys in order: {appended} rows appended; a level's first object moved, {objects} objects above level 0 and {rows} rows rewritten; the largest, {objectsLargest} objects and {rowsLargest} rows.\n"));
        Assert.True(objects < objectsLargest, $"{objects} objects above level 0 in bands, {objectsLargest} scattered");
    }

    [Fact]
    public async Task KeysThatArriveAtRandomRewriteNoMoreWithTheMoves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Keys that arrive at random overlap the level above almost everywhere, so a move is rare: the
        // stream rewrites about what it rewrites without them, and never more.
        Decoders.EnsureRegistered();
        (long rows, long bytes, long moved) = await RandomStreamAsync(trivialMoves: true, ct);
        (long rowsWithout, long bytesWithout, _) = await RandomStreamAsync(trivialMoves: false, ct);

        Console.Out.Write(FormattableString.Invariant(
            $"DATASET TRIVIAL MOVES, keys at random: with the moves {rows} rows and {bytes} bytes rewritten, {moved} objects moved; without, {rowsWithout} rows and {bytesWithout} bytes.\n"));
        Assert.True(rows <= rowsWithout, $"{rows} rows rewritten with the moves, {rowsWithout} without");
        Assert.True(bytes <= bytesWithout, $"{bytes} bytes rewritten with the moves, {bytesWithout} without");
    }

    /// <summary>The stream of the write amplification's test, leveled: the rows and bytes compaction rewrote, and the objects it moved.</summary>
    private static async Task<(long Rows, long Bytes, long Moved)> RandomStreamAsync(bool trivialMoves, CancellationToken ct)
    {
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered(), ct);
        CompactionOptions options = Options(target: 2 << 10) with { Fanout = 4, TrivialMoves = trivialMoves };
        Random random = new Random(0xA3F1);
        long rows = 0;
        long bytes = 0;
        long moved = 0;
        for (int round = 0; round < 64; round++)
        {
            await dataset.AppendAsync(Shuffled(types, schema, random.Next(1_000_000), 50 + random.Next(100), random.Next()), ct);
            while (await dataset.CompactAsync(options, ct) is { } step)
            {
                Assert.Equal(OperationOutcome.Applied, step.Outcome);
                rows += step.Rows;
                bytes += step.BytesOut;
                moved += step.ObjectsMoved;
            }
        }

        return (rows, bytes, moved);
    }

    /// <summary>
    /// Appends of consecutive keys, each past every key before it, with compaction drained after each:
    /// the rows appended, those left in level 0, the rows and bytes compaction rewrote, the objects it
    /// moved, and the levels the dataset reached. Appends of 100 rows, or of 50 to 149 when
    /// <paramref name="varied"/>, so that objects of one size class differ in size as real ones do.
    /// </summary>
    private static async Task<(long Appended, long Left, long Rows, long Bytes, long Moved, int Levels, long ObjectsAbove)> InOrderStreamAsync(
        bool trivialMoves, CancellationToken ct, bool neighbours, CompactionPick pick = CompactionPick.Auto, bool varied = false)
    {
        Random random = new Random(0x0BA4D);
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered(), ct);
        CompactionOptions options = Options(target: 2 << 10) with { Fanout = 3, TrivialMoves = trivialMoves, MergeNeighbours = neighbours, Pick = pick };
        long appended = 0;
        long rows = 0;
        long bytes = 0;
        long moved = 0;
        for (int round = 0; round < 96; round++)
        {
            int count = varied ? 50 + random.Next(100) : 100;
            await dataset.AppendAsync(Ordered(types, schema, appended, count), ct);
            appended += count;
            while (true)
            {
                await HoldsItsBandsAsync(dataset, options, ct);
                if (await dataset.CompactAsync(options, ct) is not { } step)
                {
                    break;
                }

                Assert.Equal(OperationOutcome.Applied, step.Outcome);
                rows += step.Rows;
                bytes += step.BytesOut;
                moved += step.ObjectsMoved;
            }
        }

        Assert.Equal(appended, dataset.RowCount);
        Assert.Equal(await SortedKeysAsync(appended), await KeysAsync(dataset.ScanBuilder().InKeyOrder("key")));
        long above = 0;
        for (int level = 1; level < dataset.Levels.Count; level++)
        {
            above += dataset.Levels[level].Entries;
        }

        return (appended, dataset.Levels[0].Rows, rows, bytes, moved, dataset.Levels.Count, above);
    }

    /// <summary>
    /// Holds the job due on keys in order to what keeps a level's band: a merge of neighbours spans no
    /// object of another level, and under the default pick, with the moves on, a job out of a level above
    /// 0 moves its object.
    /// </summary>
    private static async Task HoldsItsBandsAsync(VortexDataset dataset, CompactionOptions options, CancellationToken ct)
    {
        CompactionPlan plan = await dataset.PlanCompactionAsync(options, ct);
        if (plan.Job is { Trigger: CompactionTrigger.LevelSize } grown && options is { Pick: CompactionPick.Auto, TrivialMoves: true })
        {
            Assert.True(grown.Moves, $"a job out of level {grown.FromLevel} reads {grown.Inputs.Count} objects instead of moving one");
        }

        if (plan.Job is not { Trigger: CompactionTrigger.Neighbours } merge)
        {
            return;
        }

        LevelRange range = LevelRange.Of(merge.ToLevel, merge.Inputs, dataset.Snapshot.Schema.Key!);
        for (int level = 0; level < dataset.Levels.Count; level++)
        {
            if (level == merge.ToLevel)
            {
                continue;
            }

            await foreach (TreeEntry entry in dataset.Levels[level].EnumerateAsync(dataset.Snapshot.Pages, ct))
            {
                Assert.False(range.Overlaps(entry.Value), $"a merge of {merge.Inputs.Count} neighbours in level {merge.ToLevel} spans an object of level {level}");
            }
        }
    }

    [Fact]
    public async Task ASeekOpensLevelZeroAndOneObjectPerLevelAbove()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // The key cursor is held to the bound `InKeyOrder` is held to. A multi-level dataset from
        // a randomised stream; a fresh cursor per sought key, whose seek must open no more than
        // level 0's objects and one per level above it, and whose walk from there must be every
        // key at or after it, in order.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered(), ct);
        List<long> appended = await LevelledAsync(dataset, types, schema);
        appended.Sort();

        int levels = 0;
        for (int level = 1; level < dataset.Levels.Count; level++)
        {
            levels += dataset.Levels[level].Entries > 0 ? 1 : 0;
        }

        Assert.True(levels >= 2, $"the stream must fill at least two levels above 0; it filled {levels}");
        Assert.True(dataset.ObjectCount > dataset.Levels[0].Entries + levels, "some level must hold several objects");
        long bound = dataset.Levels[0].Entries + levels;
        foreach (long sought in (long[])[-5, 0, 333, 1_000, 1_777, 2_150])
        {
            await using DatasetKeyCursor cursor = await DatasetKeyCursor.OpenAsync(dataset, ct);
            bool found = await cursor.SeekAsync(FilterLiteral.From(sought), cancellationToken: ct);
            Assert.True(cursor.Cursors <= bound, $"a seek to {sought} opened {cursor.Cursors} cursors against {bound}");

            List<long> walked = [];
            for (bool any = found; any; any = await cursor.NextAsync(ct))
            {
                walked.Add(cursor.Key.SignedValue);
            }

            Assert.Equal(appended.FindAll(key => key >= sought), walked);
        }
    }

    [Fact]
    public async Task ACountOnTheKeyOpensOnlyTheObjectsTheRangeCuts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A count over a key range: the objects wholly inside the range are counted from their
        // entries; only the ones the range cuts are opened -- at most two per level above 0, plus
        // level 0's. The oracle is the keys appended.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered(), ct);
        List<long> appended = await LevelledAsync(dataset, types, schema);
        int levels = 0;
        for (int level = 1; level < dataset.Levels.Count; level++)
        {
            levels += dataset.Levels[level].Entries > 0 ? 1 : 0;
        }

        long bound = dataset.Levels[0].Entries + (2 * levels);
        long counted = 0;
        foreach ((long low, long high) in ((long, long)[])[(100, 1_900), (0, 2_200), (777, 778), (1_500, 1_200)])
        {
            DatasetScanCounters metrics = new DatasetScanCounters();
            VortexExpr range = Expr.And(
                Expr.Ge(Expr.Field("key"), Expr.Literal(FilterLiteral.From(low))),
                Expr.Lt(Expr.Field("key"), Expr.Literal(FilterLiteral.From(high))));
            long count = await dataset.ScanBuilder().Where(range).WithMetrics(metrics).CountAsync(ct);
            Assert.Equal(appended.FindAll(key => key >= low && key < high).Count, count);
            Assert.True(metrics.ObjectsOpened <= bound, $"[{low}, {high}) opened {metrics.ObjectsOpened} objects against {bound}");
            counted += metrics.ObjectsCounted;
        }

        Assert.True(counted > 0, "some object must lie wholly inside a range and be counted unopened");

        // The rank is the count below the key, by the same path.
        foreach (long key in (long[])[-1, 0, 1_000, 5_000])
        {
            Assert.Equal(appended.FindAll(k => k < key).Count, await dataset.RankAsync(FilterLiteral.From(key), ct));
        }

        // A filter the key's summaries cannot count opens what the summaries keep, and answers the same.
        DatasetScanCounters other = new DatasetScanCounters();
        VortexExpr measure = Expr.Lt(Expr.Field("measure"), Expr.Literal(FilterLiteral.From(100.0)));
        Assert.Equal(appended.FindAll(key => key / 4.0 < 100.0).Count, await dataset.ScanBuilder().Where(measure).WithMetrics(other).CountAsync(ct));
        Assert.Equal(0, other.ObjectsCounted);
    }

    [Fact]
    public async Task OutputsAreRolledAtTheDestinationSizeAndStayKeyDisjoint()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A compaction writes one or more outputs at the target size of the destination level,
        // whose objects must stay key-disjoint. A target below one object's size forces both.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered(), ct);
        foreach (int residue in (int[])[3, 1, 0, 2])
        {
            await dataset.AppendAsync(Batches(types, schema, residue), ct);
        }

        // Big enough a fan-out that level 1 is not immediately over its own size, small enough a
        // target that the merge has to roll.
        CompactionOptions options = Options(target: 2 << 10) with { Fanout = 1_000 };
        CompactionResult result = Assert.IsType<CompactionResult>(await dataset.CompactAsync(options, ct));
        Assert.True(result.ObjectsOut > 1, $"a target of 2 KiB must roll; it wrote {result.ObjectsOut}");
        Assert.Equal(Rows, result.Rows);
        Assert.Equal(Rows, dataset.RowCount);

        List<(long Min, long Max)> ranges = await RangesAsync(dataset, level: 1);
        Assert.Equal(result.ObjectsOut, ranges.Count);
        for (int i = 1; i < ranges.Count; i++)
        {
            Assert.True(
                ranges[i - 1].Max < ranges[i].Min,
                $"object {i - 1} ends at {ranges[i - 1].Max} and object {i} starts at {ranges[i].Min}");
        }

        // And the rows are still every key, once, in order.
        Assert.Equal(await SortedKeysAsync(), await KeysAsync(dataset.ScanBuilder()));

        Console.Out.Write(FormattableString.Invariant(
            $"DATASET COMPACTION ROLL: a target of 2 KiB split {result.Rows} rows into {result.ObjectsOut} key-disjoint objects at level 1.\n"));
    }

    [Fact]
    public async Task ATieredCompactionConcatenatesAndKeepsTheDatasetsRowOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // The default style is leveled when a clustering key is declared and tiered otherwise. A
        // tiered compaction is a concatenation, and without a clustering key the dataset's order is
        // the first row position — so the rows must come out in exactly the same sequence.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Unclustered(), ct);
        for (int i = 0; i < 6; i++)
        {
            await dataset.AppendAsync(Shuffled(types, schema, i * 100, 100, seed: i + 1), ct);
        }

        List<long> before = await KeysAsync(dataset.ScanBuilder());
        CompactionOptions options = Options(target: 1 << 20) with { LevelZeroCeiling = 3 };
        CompactionPlan plan = await dataset.PlanCompactionAsync(options, ct);
        Assert.Equal(CompactionStyle.Tiered, plan.Style);
        Assert.False(plan.IsKeyed);

        CompactionResult result = Assert.IsType<CompactionResult>(await dataset.CompactAsync(options, ct));
        Assert.Equal(6, result.ObjectsIn);
        Assert.Equal(1, result.ObjectsOut);
        Assert.Equal(600, dataset.RowCount);

        // The same rows in the same sequence, which is what a concatenation promises and a merge
        // does not: these keys are shuffled inside each object and still come back shuffled.
        Assert.Equal(before, await KeysAsync(dataset.ScanBuilder()));
        Assert.Equal(before, await KeysAsync(dataset.ScanBuilder().Rows(0, 600)));
        Assert.Equal(before.GetRange(150, 300), await KeysAsync(dataset.ScanBuilder().Rows(150, 450)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATieredCompactionMovesTheObjectsAsLargeAsTheLevelAboveAimsAtAndKeepsTheRowOrder(bool moves)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Appends of 1,000 rows among appends of 50, under a level 1 whose objects aim at the bytes of the smallest of the
        // large ones: those move whole, their objects kept under their keys, and the small ones between them are
        // concatenated. Moved or not, the rows keep their order, and the objects' positions follow one another.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Unclustered(), ct);
        int[] sizes = [1_000, 50, 50, 1_000, 1_000, 50, 50, 50, 1_000, 50];
        long rows = 0;
        for (int i = 0; i < sizes.Length; i++)
        {
            await dataset.AppendAsync(Shuffled(types, schema, rows, sizes[i], seed: i + 1), ct);
            rows += sizes[i];
        }

        List<(TreeEntry Tree, ObjectEntry Entry)> appended = await EntriesAsync(dataset, 0);
        long large = appended.Where(o => o.Entry.Rows == 1_000).Min(o => o.Entry.Bytes);
        Assert.True(2 * appended.Where(o => o.Entry.Rows == 50).Max(o => o.Entry.Bytes) < large, "a small object must stand under half the target");

        List<long> before = await KeysAsync(dataset.ScanBuilder());
        CompactionOptions options = new CompactionOptions
        {
            LevelZeroCeiling = 2,
            TargetBytesAtLevelOne = large,
            Fanout = 1_000,
            MaxObjectBytes = 1L << 30,
            TrivialMoves = moves,
        };

        long moved = 0;
        long jobs = 0;
        while (await dataset.CompactAsync(options, ct) is { } done)
        {
            Assert.Equal((CompactionTrigger.LevelZeroCeiling, 0, 1), (done.Trigger, done.FromLevel, done.ToLevel));
            moved += done.ObjectsMoved;
            jobs++;
        }

        // Ten objects over a ceiling of two: moved, the large one, the two small ones concatenated, the two large ones moved,
        // the three small ones concatenated, and the last large and small ones stay; without moves, all ten concatenated
        // into objects of the target.
        Assert.Equal((moves ? 4L : 1L, moves ? 3L : 0L), (jobs, moved));
        Assert.Equal(rows, dataset.RowCount);
        Assert.Equal(before, await KeysAsync(dataset.ScanBuilder()));
        Assert.Equal(before.GetRange(500, 2_000), await KeysAsync(dataset.ScanBuilder().Rows(500, 2_500)));

        List<(TreeEntry Tree, ObjectEntry Entry)> above = await EntriesAsync(dataset, 1);
        HashSet<UInt128> kept = [.. above.Select(o => o.Entry.Uid)];
        Assert.Equal(moves ? 3 : 0, appended.Take(5).Count(o => kept.Contains(o.Entry.Uid)));
        Assert.Equal(moves ? 5 : 0, moves ? above.Count : (await EntriesAsync(dataset, 0)).Count);

        List<(long Position, long Rows)> placed = [.. above.Concat(await EntriesAsync(dataset, 0))
            .Select(o => (VortexDataset.PositionAt(o.Tree.Key.Span), o.Entry.Rows))
            .OrderBy(o => o.Item1)];
        long next = 0;
        foreach ((long position, long held) in placed)
        {
            Assert.Equal(next, position);
            next += held;
        }

        Assert.Equal(rows, next);
    }

    [Fact]
    public async Task ATieredCompactionOfAppendsOfAlternateSizesKeepsFewSmallObjects()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Appends of 1,000 rows and of 20 in turn, each followed by the compactions it makes due: every small object lies
        // alone between two large ones. Moved alone, each would climb every level as it is, the objects as many as the
        // appends. A small one joins the large one after it when the two fit the level's target: the objects above level 0
        // that hold a small append's rows alone are at most one a level, at a run's end.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Unclustered(), ct);
        await dataset.AppendAsync(Shuffled(types, schema, 0, 1_000, seed: 1), ct);
        long large = (await EntriesAsync(dataset, 0))[0].Entry.Bytes;
        CompactionOptions options = new CompactionOptions
        {
            LevelZeroCeiling = 2,
            TargetBytesAtLevelOne = large,
            Fanout = 4,
            MaxObjectBytes = 2 * large,
        };

        long rows = 1_000;
        for (int pair = 0; pair < 40; pair++)
        {
            await dataset.AppendAsync(Shuffled(types, schema, rows, 20, seed: (2 * pair) + 2), ct);
            rows += 20;
            await DrainAsync();
            await dataset.AppendAsync(Shuffled(types, schema, rows, 1_000, seed: (2 * pair) + 3), ct);
            rows += 1_000;
            await DrainAsync();
        }

        int alone = 0;
        int objects = 0;
        for (int level = 1; level < dataset.Levels.Count; level++)
        {
            foreach ((TreeEntry _, ObjectEntry entry) in await EntriesAsync(dataset, level))
            {
                objects++;
                alone += entry.Rows == 20 ? 1 : 0;
            }
        }

        Assert.Equal(rows, dataset.RowCount);
        Assert.True(alone <= dataset.Levels.Count, $"{alone} small objects alone among {objects} above level 0, over {dataset.Levels.Count} levels");

        async Task DrainAsync()
        {
            while (await dataset.CompactAsync(options, ct) is not null)
            {
            }
        }
    }

    private static async Task<List<(TreeEntry Tree, ObjectEntry Entry)>> EntriesAsync(VortexDataset dataset, int level)
    {
        List<(TreeEntry, ObjectEntry)> entries = [];
        await foreach (TreeEntry entry in dataset.Levels[level].EnumerateAsync(dataset.Pages, TestContext.Current.CancellationToken))
        {
            entries.Add((entry, ObjectEntry.FromBytes(entry.Value)));
        }

        return entries;
    }

    [Fact]
    public async Task AKeyedDatasetCompactsInTheLevelsItsLayoutDeclares()
    {
        // A key without a partition lays the dataset out in levels, key-disjoint above 0, which the key cursor, a delete and
        // a rank take them to be: every writer compacts in them, whatever style its own options ask.
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered(), ct);
        foreach (int residue in (int[])[3, 1, 0, 2])
        {
            await dataset.AppendAsync(Batches(types, schema, residue), ct);
        }

        Assert.Equal(LayoutOrganization.Leveled, dataset.Snapshot.Header.Layout!.Organized);
        CompactionOptions tiered = Options(target: 1 << 20) with { Style = CompactionStyle.Tiered };
        Assert.Equal(CompactionStyle.Leveled, (await dataset.PlanCompactionAsync(tiered, ct)).Style);
        Assert.Equal(CompactionStyle.Leveled, (await dataset.PlanCompactionAsync(Options(target: 1 << 20), ct)).Style);
    }

    [Fact]
    public async Task ATieredRunPastTheFirstRowsTakesItsPlaceInTheOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // The second compaction of level 0 concatenates a run that starts six hundred rows in, past
        // the object the first one left in level 1: its output goes where the run was, or a scan
        // would answer its rows first.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Unclustered(), ct);
        CompactionOptions options = Options(target: 1 << 20) with { LevelZeroCeiling = 3 };
        for (int round = 0; round < 2; round++)
        {
            for (int i = 0; i < 6; i++)
            {
                await dataset.AppendAsync(Shuffled(types, schema, (round * 600) + (i * 100), 100, seed: (round * 6) + i + 1), ct);
            }

            List<long> before = await KeysAsync(dataset.ScanBuilder());
            CompactionJob job = Assert.IsType<CompactionJob>((await dataset.PlanCompactionAsync(options, ct)).Job);
            Assert.Equal((CompactionTrigger.LevelZeroCeiling, 6, round * 600L), (job.Trigger, job.Inputs.Count, job.FirstRow));
            Assert.NotNull(await dataset.CompactAsync(options, ct));
            Assert.Equal(before, await KeysAsync(dataset.ScanBuilder()));
            Assert.Equal(before.GetRange(round * 600, 600), await KeysAsync(dataset.ScanBuilder().Rows(round * 600, (round + 1) * 600)));
        }

        List<long> positions = [];
        await foreach (TreeEntry entry in dataset.Levels[1].EnumerateAsync(dataset.Pages, ct))
        {
            positions.Add(VortexDataset.PositionAt(entry.Key.Span));
        }

        Assert.Equal([0L, 600L], positions);
    }

    [Fact]
    public async Task ALevelAboveItsSizeIsCompactedIntoTheOneAbove()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // The level-size trigger. Level 0 goes up first, into a level 1 that holds it, in objects the
        // layout caps at 4 KiB; then, under a level 1 of 4 KiB, level 1 is over its size, and the next
        // step moves it to level 2 — the lowest level over its size first.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered(objectBytes: 4 << 10), ct);
        foreach (int residue in (int[])[3, 1, 0, 2])
        {
            await dataset.AppendAsync(Batches(types, schema, residue), ct);
        }

        CompactionOptions roomy = Options(target: 1 << 20);
        CompactionPlan first = await dataset.PlanCompactionAsync(roomy, ct);
        Assert.Equal(CompactionTrigger.LevelZeroCeiling, first.Job!.Trigger);
        Assert.Equal(1, first.Job.ToLevel);
        _ = await dataset.CompactAsync(roomy, ct);
        Assert.True(dataset.Levels[1].Entries > 1, "the capped outputs must be several objects");

        // A target of 2 KiB and a fan-out of 2: level 1 holds at most 4 KiB, and the rolled outputs
        // are well past it.
        CompactionOptions options = Options(target: 2 << 10) with { Fanout = 2 };
        CompactionPlan second = await dataset.PlanCompactionAsync(options, ct);
        Assert.Equal(CompactionTrigger.LevelSize, second.Job!.Trigger);
        Assert.Equal(1, second.Job.FromLevel);
        Assert.Equal(2, second.Job.ToLevel);

        CompactionResult moved = Assert.IsType<CompactionResult>(await dataset.CompactAsync(options, ct));
        Assert.Equal(1, moved.FromLevel);
        Assert.Equal(2, moved.ToLevel);
        Assert.True(dataset.Levels.Count >= 3);
        Assert.Equal(Rows, dataset.RowCount);
        Assert.Equal(await SortedKeysAsync(), await KeysAsync(dataset.ScanBuilder()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoCompactionsIntoOneLevelFromTwoLevelsLeaveItKeyDisjoint(bool trivialMove)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Two compactions write into level 2 and share no input. B plans, on one version, to move an
        // object of level 1 into level 2, where nothing holds its keys yet. Before B commits, level 0
        // fills past what level 1 may hold and empties straight into level 2, inside B's range, through
        // A, in another process. B's input is still where B read it, unchanged: what moved is the level
        // B writes into, which its commit has to look at again. B merges its object into level 2, or,
        // the object fitting what level 2 targets, moves it there whole, which is no less a commit
        // into that part of the level.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset first = await VortexDataset.CreateAsync(store, schema, Clustered(), ct);
        await first.AppendAsync(Ordered(types, schema, 0, 200), ct);
        await first.AppendAsync(Ordered(types, schema, 1_000, 50), ct);
        await MoveAsync(first, from: 0, to: 1);
        List<long> appended = [.. Enumerable.Range(0, 200).Select(key => (long)key), .. Enumerable.Range(1_000, 50).Select(key => (long)key)];

        // Three levels at most, so that a level 0 over level 1's size empties into level 2, and a level
        // 1 that holds less than its two objects, so that both levels are over their size at once:
        // a few bytes to merge, or, to move, the larger object and not both, which is also what an
        // object written into level 2 then targets, a fan-out of 10 above.
        long[] sizes = await SizesAsync(first, level: 1);
        long capacity = trivialMove ? (sizes.Max() + sizes.Sum()) / 2 : 10;
        CompactionOptions options = new CompactionOptions { LevelZeroCeiling = 2, TargetBytesAtLevelOne = capacity / 10, MaxLevels = 3 };

        // B, planned on this version: level 1 over its size, its largest object into an empty level 2.
        await using VortexDataset second = await VortexDataset.OpenAsync(store, Clustered(), ct);
        CompactionJob moving = Assert.IsType<CompactionJob>((await second.PlanCompactionAsync(options, ct)).Job);
        Assert.Equal((CompactionTrigger.LevelSize, 1, 2, trivialMove), (moving.Trigger, moving.FromLevel, moving.ToLevel, moving.Moves));
        ObjectEntry source = Assert.Single(moving.Inputs).Entry;
        Assert.True(source.Summaries.TryGet("key", out ColumnSummary range));
        long low = range.Min.SignedValue;

        // A: level 0 fills inside B's range, and empties into level 2.
        for (int i = 0; i < 3; i++)
        {
            await first.AppendAsync(Ordered(types, schema, low + 10 + (i * 10), 10), ct);
            appended.AddRange(Enumerable.Range((int)low + 10 + (i * 10), 10).Select(key => (long)key));
        }

        CompactionResult drained = Assert.IsType<CompactionResult>(await first.CompactAsync(options, ct));
        Assert.Equal((0, 2, OperationOutcome.Applied), (drained.FromLevel, drained.ToLevel, drained.Outcome));

        // B commits now. Its input is in level 1 as it read it, and level 2 holds A's rows inside the
        // range B writes: B's outputs would overlap them, so B is abandoned, as a compaction whose input
        // went is, and leaves its outputs to vacuum.
        CompactionResult late = Assert.IsType<CompactionResult>((await DatasetCompactor.RunAsync(second, moving, ct)).Compacted);
        Assert.Equal((OperationOutcome.Abandoned, trivialMove ? 1L : 0L), (late.Outcome, late.ObjectsMoved));
        await second.RefreshAsync(ct);
        await AssertInvariantAsync(second, options, appended);

        // The next plan takes A's outputs as inputs of the same move, and the levels stay disjoint.
        while (await second.CompactAsync(options, ct) is { } step)
        {
            Assert.Equal(OperationOutcome.Applied, step.Outcome);
            await AssertInvariantAsync(second, options, appended);
        }

        // A walk of the key meets both copies of a key A appended inside B's range. Over two objects
        // of one level that overlap, it met one: a level is walked one object at a time, so the step
        // past the first object's rows of a key passed over the other's, and the count at the key
        // said 1, silently.
        List<long> sorted = [.. appended.Order()];
        Assert.Equal(sorted, await KeysAsync(second.ScanBuilder().InKeyOrder("key")));
        await using DatasetKeyCursor cursor = await DatasetKeyCursor.OpenAsync(second, ct);
        Assert.True(await cursor.SeekAsync(FilterLiteral.From(low + 20), SeekMode.AtOrAfter, ct));
        Assert.Equal(2, await cursor.CountAtKeyAsync(ct));
        List<long> walked = [cursor.Key.SignedValue];
        while (await cursor.NextAsync(ct))
        {
            walked.Add(cursor.Key.SignedValue);
        }

        Assert.Equal(sorted.Where(key => key >= low + 20), walked);
    }

    [Fact]
    public async Task TheTopLevelOfACappedDatasetHasNoSize()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // The header's `Levels`: the same data as above, where level 1 went over its size
        // and moved up. Capped at two levels, level 1 is the top: it only grows, and a drain ends.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(
            store, schema, Clustered() with { Compaction = new CompactionSettings(2, 0, 0) }, ct);
        Assert.Equal(2, dataset.Compaction.Levels);
        foreach (int residue in (int[])[3, 1, 0, 2])
        {
            await dataset.AppendAsync(Batches(types, schema, residue), ct);
        }

        CompactionOptions options = Options(target: 2 << 10) with { Fanout = 2 };
        Assert.Equal(CompactionTrigger.LevelZeroCeiling, (await dataset.PlanCompactionAsync(options, ct)).Job!.Trigger);
        _ = await dataset.CompactAsync(options, ct);
        Assert.True(dataset.Levels[1].Entries > 1);

        Assert.Null((await dataset.PlanCompactionAsync(options, ct)).Job);
        Assert.Equal(2, dataset.Levels.Count);
        Assert.Equal(await SortedKeysAsync(), await KeysAsync(dataset.ScanBuilder()));

        // And a cap that leaves level 0 nowhere to go is refused where it is stated.
        Assert.Throws<ArgumentOutOfRangeException>(() => new CompactionOptions { MaxLevels = 1 });
    }

    [Fact]
    public async Task AShuffledAppendIsWrittenInKeyOrderWithNoRun()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // An append of keys in any order is sorted as it is written (spec A, 4): its object holds them in the key's order,
        // which a walk by key and a plain read both give, with no run beside them.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered(), ct);
        const int Keys = 150_000;
        await dataset.AppendAsync(Shuffled(types, schema, 0, Keys, 11), ct);

        ObjectEntry appended = Assert.Single(await ObjectsAsync(dataset));
        Assert.False(await HasRunAsync(store, appended, ct), "a sorted object keeps no run");
        Assert.Equal(Enumerable.Range(0, Keys).Select(key => (long)key), await KeysAsync(dataset.ScanBuilder().InKeyOrder("key")));
        Assert.Equal(Enumerable.Range(0, Keys).Select(key => (long)key), await KeysAsync(dataset.ScanBuilder()));
    }

    [Fact]
    public void ALevelHoldsFanoutTimesTheOneBelowWhateverTheCapOnAnObject()
    {
        // Objects stop growing at the cap; the levels do not, or a dataset would need a level for
        // every F capped objects rather than one for every factor of F.
        CompactionOptions options = new CompactionOptions { TargetBytesAtLevelOne = 1 << 20, Fanout = 10, MaxObjectBytes = 16 << 20 };
        Assert.Equal(1L << 20, options.TargetBytes(1));
        Assert.Equal(10L << 20, options.TargetBytes(2));
        Assert.Equal(16L << 20, options.TargetBytes(3));
        Assert.Equal(16L << 20, options.TargetBytes(6));
        Assert.Equal(10L << 20, options.CapacityBytes(1));
        Assert.Equal(1_000L << 20, options.CapacityBytes(3));
        Assert.Equal(1_000_000L << 20, options.CapacityBytes(6));
        Assert.Equal(long.MaxValue, options.CapacityBytes(40));

        // Level 0 empties into the first level that holds it, and never past the top a cap allows.
        Assert.Equal(1, options.LevelZeroDestination(1));
        Assert.Equal(1, options.LevelZeroDestination(10L << 20));
        Assert.Equal(2, options.LevelZeroDestination((10L << 20) + 1));
        Assert.Equal(4, options.LevelZeroDestination(5L << 30));
        Assert.Equal(2, (options with { MaxLevels = 3 }).LevelZeroDestination(5L << 30));
        Assert.Equal(1, (options with { Fanout = 1 }).LevelZeroDestination(5L << 30));
    }

    [Fact]
    public async Task SmallCommitsMergeIntoLevelOneAndALoadGoesPastTheLevelsItWouldOverflow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Level 0 empties into the first level that holds it: a few small commits into a small
        // level 1, rewriting a few times their size rather than every row the dataset holds; and a
        // load many times that size past the levels it would only overflow, written once rather
        // than once per level on its way up.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered(), ct);

        // Level 1 holds 10 KiB, level 2 100 KiB, level 3 1 MiB: appends are written sorted, which takes their keys a few
        // bytes each.
        CompactionOptions options = Options(target: 1 << 10);
        List<long> appended = [];
        for (int commit = 0; commit < 3; commit++)
        {
            await dataset.AppendAsync(Ordered(types, schema, commit * 20, 20), ct);
            appended.AddRange(Enumerable.Range(commit * 20, 20).Select(key => (long)key));
        }

        CompactionJob small = (await dataset.PlanCompactionAsync(options, ct)).Job!;
        Assert.InRange(small.Bytes, 1, options.CapacityBytes(1));
        Assert.Equal(1, small.ToLevel);
        while (await dataset.CompactAsync(options, ct) is not null)
        {
        }

        for (int load = 0; load < 3; load++)
        {
            await dataset.AppendAsync(Shuffled(types, schema, 1_000 + (load * 50_000), 50_000, load), ct);
            appended.AddRange(Enumerable.Range(1_000 + (load * 50_000), 50_000).Select(key => (long)key));
        }

        CompactionJob large = (await dataset.PlanCompactionAsync(options, ct)).Job!;
        Assert.InRange(large.Bytes, options.CapacityBytes(2) + 1, options.CapacityBytes(3));
        Assert.Equal(3, large.ToLevel);
        Assert.Equal(3, large.Inputs.Count);
        CompactionResult moved = Assert.IsType<CompactionResult>(await dataset.CompactAsync(options, ct));
        Assert.Equal(3, moved.ToLevel);
        Assert.Equal(150_000, moved.Rows);

        // The small commits stay in level 1, an object each at most: twenty rows of two columns already hold a kibibyte of
        // data there, the chunks' own fixed cost, and an object of level 1 ends at that size.
        Assert.InRange(dataset.Levels[1].Entries, 1, 3);
        Assert.Equal(0, dataset.Levels[2].Entries);
        await AssertInvariantAsync(dataset, options, appended);
        Console.Out.Write(FormattableString.Invariant(
            $"DATASET LEVEL ZERO DESTINATION: {small.Bytes} bytes of small commits went to level {small.ToLevel}, a load of {large.Bytes} to level {large.ToLevel}.\n"));
    }

    [Fact]
    public async Task APlanReadsEntriesAndChangesNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Compaction is the user's background job, so planning must be pure: a caller
        // reads what it would cost and decides. The version does not move and no object is written.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Clustered(), ct);
        foreach (int residue in (int[])[3, 1, 0, 2])
        {
            await dataset.AppendAsync(Batches(types, schema, residue), ct);
        }

        ulong version = dataset.Version;
        long objects = store.Count;
        CompactionPlan plan = await dataset.PlanCompactionAsync(Options(target: 1 << 20), ct);

        Assert.Equal(version, dataset.Version);
        Assert.Equal(objects, store.Count);
        Assert.Equal(version, plan.Version);
        Assert.True(plan.HasWork);
        Assert.Equal([(long)Objects], plan.ObjectsByLevel);
        Assert.Equal(plan.Job!.Bytes, plan.BytesByLevel[0]);
        Assert.Equal(0, plan.FragmentedObjects);

        // Under the specification's own ceiling of eight, four objects are not due at all.
        CompactionPlan idle = await dataset.PlanCompactionAsync(cancellationToken: ct);
        Assert.False(idle.HasWork);
        Assert.Null(idle.Job);
        Assert.Equal(0, idle.Lag);
    }

    [Fact]
    public async Task ACompositeClusteringKeyIsMergedThroughItsRun()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A composite key's objects are read by `InKeyOrder(paths)` over the mandatory composite
        // run and merged on the tuple. Four interleaved, shuffled objects; the output is one
        // object in tuple order, and the dataset reads back in that order.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        DatasetOptions composite = Unclustered() with { Layout = new DatasetLayout { SortKey = [LayoutValue.Column("key"), LayoutValue.Column("measure")] } };
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, composite, ct);
        foreach (int residue in (int[])[3, 1, 0, 2])
        {
            await dataset.AppendAsync(Batches(types, schema, residue), ct);
        }

        CompactionOptions options = Options(target: 1 << 20);
        CompactionResult result = Assert.IsType<CompactionResult>(await dataset.CompactAsync(options, ct));
        Assert.Equal(OperationOutcome.Applied, result.Outcome);
        Assert.Equal((Objects, 1L, (long)Rows), (result.ObjectsIn, result.ObjectsOut, result.Rows));
        Assert.Equal(CompactionStyle.Leveled, result.Style);

        // The one output, read in its own file order, is the tuple order; and the dataset's
        // key-ordered read on the tuple, in both directions, is the same rows.
        Assert.Equal(await SortedKeysAsync(), await KeysAsync(dataset.ScanBuilder()));
        Assert.Equal(await SortedKeysAsync(), await KeysAsync(dataset.ScanBuilder().InKeyOrder(["key", "measure"])));
        List<long> descending = await SortedKeysAsync();
        descending.Reverse();
        Assert.Equal(descending, await KeysAsync(dataset.ScanBuilder().InKeyOrder(["key", "measure"], descending: true)));
    }

    [Fact]
    public async Task AKeyOverColumnsThatMayHoldANullSortsItsNullsLast()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A null sorts after every value of its component (spec A, 2): a key of a nullable column, one under a struct that
        // may be null and a composite one over a nullable column are taken when the dataset is created; the first takes rows
        // from two handles and reads them back in its order, nulls last. The merge of such keys is the test below's.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType flat = types.Struct(
            ["measure", "key"],
            [types.Primitive(PType.F64, Nullability.Nullable), types.Primitive(PType.I64, Nullability.NonNullable)],
            Nullability.NonNullable);
        DType nested = types.Struct(
            ["origin", "measure"],
            [types.Struct(["country"], [types.Utf8(Nullability.NonNullable)], Nullability.Nullable), types.Primitive(PType.F64, Nullability.Nullable)],
            Nullability.NonNullable);
        DType composite = types.Struct(
            ["key", "measure"],
            [types.Primitive(PType.I64, Nullability.NonNullable), types.Primitive(PType.F64, Nullability.Nullable)],
            Nullability.NonNullable);
        foreach ((DType schema, string[] key) in ((DType, string[])[])[(nested, ["origin.country"]), (composite, ["key", "measure"])])
        {
            await using MemoryObjectStore store = new MemoryObjectStore();
            await using VortexDataset created = await VortexDataset.CreateAsync(
                store, schema, Unclustered() with { Layout = new DatasetLayout { SortKey = [.. key.Select(LayoutValue.Column)] } }, ct);
            Assert.Equal(1UL, await DatasetCommitter.NewestVersionAsync(store, ct));
        }

        await using MemoryObjectStore earlier = new MemoryObjectStore();
        await using (VortexDataset created = await VortexDataset.CreateAsync(
            earlier, flat, Unclustered() with { Layout = new DatasetLayout { SortKey = [LayoutValue.Column("measure")] } }, ct))
        {
            await created.AppendAsync(NullableMeasures(types, flat, residue: 0, nullEvery: 7, measureFirst: true), ct);
        }

        await using VortexDataset reopened = await VortexDataset.OpenAsync(earlier, Unclustered(), ct);
        await reopened.AppendAsync(NullableMeasures(types, flat, residue: 1, nullEvery: 7, measureFirst: true), ct);
        List<double?> measures = await MeasuresAsync(reopened.ScanBuilder().InKeyOrder("measure"));
        Assert.Equal("measure", reopened.Key!.Paths[0]);
        Assert.Equal(2 * PerObject, measures.Count);
        Assert.Contains(null, measures);
        Assert.All(measures.SkipWhile(m => m is not null), m => Assert.Null(m));
    }

    [Fact]
    public async Task TheNullKeysOfOneColumnAreMergedLast()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A dataset of a nullable key, its key column holding nulls, compacts. The core's key-ordered read delivers them last, which is where the merge's row
        // encoding sorts them, so no row is dropped and the output reads back keyed rows first,
        // nulls after.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = types.Struct(
            ["measure", "key"],
            [types.Primitive(PType.F64, Nullability.Nullable), types.Primitive(PType.I64, Nullability.NonNullable)],
            Nullability.NonNullable);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(
            store, schema, Unclustered() with { Layout = new DatasetLayout { SortKey = [LayoutValue.Column("measure")] } }, ct);
        foreach (int residue in (int[])[3, 1, 0, 2])
        {
            await dataset.AppendAsync(NullableMeasures(types, schema, residue, nullEvery: 7, measureFirst: true), ct);
        }

        // Before any compaction, the read merge across the four objects puts them in the same place,
        // in both directions: the merge encodes nulls last because the core delivers them last. The
        // row encoding's own default puts them first, and a null head would then go out before
        // another object's largest keys.
        foreach (bool descending in (bool[])[false, true])
        {
            List<double?> merged = await MeasuresAsync(dataset.ScanBuilder().InKeyOrder("measure", descending));
            int tail = merged.Count(m => m is null);
            Assert.Equal(Rows, merged.Count);
            Assert.All(merged.Skip(merged.Count - tail), m => Assert.Null(m));
            List<double?> keys = [.. merged.Take(merged.Count - tail)];
            Assert.Equal(descending ? keys.OrderDescending() : keys.Order(), keys);
        }

        CompactionResult result = Assert.IsType<CompactionResult>(
            await dataset.CompactAsync(Options(target: 1 << 20), ct));
        Assert.Equal((long)Rows, result.Rows);

        List<double?> measures = await MeasuresAsync(dataset.ScanBuilder());
        int nulls = measures.Count(m => m is null);
        Assert.True(nulls > 0);
        Assert.All(measures.Take(measures.Count - nulls), m => Assert.NotNull(m));
        Assert.All(measures.Skip(measures.Count - nulls), m => Assert.Null(m));
        List<double?> keyed = [.. measures.Take(measures.Count - nulls)];
        Assert.Equal(keyed.Order(), keyed);
    }

    /// <summary>
    /// A randomised append stream drained into several levels of several objects each; the keys
    /// appended, as the oracle.
    /// </summary>
    private static async Task<List<long>> LevelledAsync(VortexDataset dataset, DTypeArena types, DType schema)
    {
        CompactionOptions options = Options(target: 3 << 10) with { Fanout = 3 };
        Random random = new Random(0x5A1AD);
        List<long> appended = [];
        for (int round = 0; round < 24; round++)
        {
            int count = 40 + random.Next(120);
            long from = random.Next(2_000);
            await dataset.AppendAsync(Shuffled(types, schema, from, count, random.Next()));
            for (int i = 0; i < count; i++)
            {
                appended.Add(from + i);
            }

            if (random.Next(2) == 0)
            {
                while (await dataset.CompactAsync(options) is not null)
                {
                }
            }
        }

        return appended;
    }

    /// <summary>The first column of every batch, a nullable f64, in delivery order.</summary>
    private static async Task<List<double?>> MeasuresAsync(DatasetScanBuilder scan)
    {
        List<double?> measures = [];
        await foreach (RecordBatch batch in scan.ExecuteAsync())
        {
            VortexColumn column = batch.Column(0);
            ReadOnlySpan<double> values = column.AsPrimitive<double>().Values;
            for (int i = 0; i < batch.RowCount; i++)
            {
                measures.Add(column.IsValid(i) ? values[i] : null);
            }
        }

        return measures;
    }

    /// <summary>
    /// One object's rows with a nullable f64: the keys congruent to <paramref name="residue"/> mod
    /// four, every <paramref name="nullEvery"/>-th measure null.
    /// </summary>
    private static async IAsyncEnumerable<RecordBatch> NullableMeasures(
        DTypeArena types, DType schema, int residue, int nullEvery, bool measureFirst = false)
    {
        int count = PerObject;
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer keyBuffer = arena.Allocate(count * sizeof(long), sizeof(long), out Span<byte> keyBytes);
        VortexBuffer measureBuffer = arena.Allocate(count * sizeof(double), sizeof(double), out Span<byte> measureBytes);
        VortexBuffer bits = arena.Allocate((count + 7) / 8, 8, out Span<byte> valid);
        valid.Clear();
        Span<long> keys = MemoryMarshal.Cast<byte, long>(keyBytes);
        Span<double> measures = MemoryMarshal.Cast<byte, double>(measureBytes);
        for (int row = 0; row < count; row++)
        {
            long key = ((long)row * Objects) + residue;
            keys[row] = key;
            measures[row] = ((key * 37) % 101) / 4.0;
            if (key % nullEvery != 0)
            {
                valid[row >> 3] |= (byte)(1 << (row & 7));
            }
        }

        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType f64 = types.Primitive(PType.F64, Nullability.Nullable);
        int validity = arena.AddBool(types.Bool(Nullability.NonNullable), count, Validity.NonNullable, bits, 0);
        int keyNode = arena.AddPrimitive(i64, count, Validity.NonNullable, PType.I64, keyBuffer);
        int measureNode = arena.AddPrimitive(f64, count, Validity.Bitmap(validity), PType.F64, measureBuffer);
        int root = arena.AddStruct(
            schema, count, Validity.NonNullable, measureFirst ? [measureNode, keyNode] : [keyNode, measureNode]);
        using RecordBatch batch = new RecordBatch(arena, root, 0);
        yield return batch;
        await Task.CompletedTask;
    }

    /// <summary>
    /// The invariant the levels keep, asked of a version rather than assumed of it: every level
    /// above 0 key-disjoint, level 0 inside its ceiling, and every appended row held.
    /// </summary>
    private static async Task AssertInvariantAsync(
        VortexDataset dataset, CompactionOptions options, List<long> appended)
    {
        for (int level = 1; level < dataset.Levels.Count; level++)
        {
            List<(long Min, long Max)> ranges = await RangesAsync(dataset, level);
            for (int i = 1; i < ranges.Count; i++)
            {
                Assert.True(
                    ranges[i - 1].Max < ranges[i].Min,
                    $"level {level}: [{ranges[i - 1].Min}, {ranges[i - 1].Max}] then [{ranges[i].Min}, {ranges[i].Max}]");
            }
        }

        // The ceiling trigger is the first one checked, so the step that follows a level-0 overflow
        // is the one that empties it: after any step at all, level 0 is inside its bound.
        Assert.True(dataset.Levels[0].Entries <= options.LevelZeroCeiling);
        Assert.Equal(appended.Count, dataset.RowCount);

        List<long> sorted = [.. appended];
        sorted.Sort();
        List<long> held = await KeysAsync(dataset.ScanBuilder());
        held.Sort();
        Assert.Equal(sorted, held);
    }

    /// <summary>
    /// Moves every object of one level into another by hand, through the replacement a compaction
    /// commits, each under the tree key it had.
    /// </summary>
    private static async Task MoveAsync(VortexDataset dataset, int from, int to)
    {
        List<(int Level, ReadOnlyMemory<byte> Key)> inputs = [];
        List<(int Level, ReadOnlyMemory<byte> Key, ObjectEntry Entry)> outputs = [];
        await foreach (TreeEntry entry in dataset.Levels[from].EnumerateAsync(dataset.Pages, default))
        {
            byte[] key = entry.Key.ToArray();
            inputs.Add((from, key));
            outputs.Add((to, key, ObjectEntry.FromBytes(entry.Value.Span)));
        }

        CommitResult moved = await dataset.CommitAsync([new DatasetOperation.ReplaceObjects(inputs, outputs)], default);
        Assert.Equal([OperationOutcome.Applied], moved.Outcomes);
    }

    /// <summary>The bytes of every object of one level, in the tree's order.</summary>
    private static async Task<long[]> SizesAsync(VortexDataset dataset, int level)
    {
        List<long> sizes = [];
        await foreach (TreeEntry entry in dataset.Levels[level].EnumerateAsync(dataset.Pages, default))
        {
            sizes.Add(ObjectEntry.FromBytes(entry.Value.Span).Bytes);
        }

        return [.. sizes];
    }

    /// <summary>The key range of every object of one level, in the tree's order.</summary>
    private static async Task<List<(long Min, long Max)>> RangesAsync(VortexDataset dataset, int level)
    {
        List<(long Min, long Max)> ranges = [];
        await foreach (TreeEntry entry in dataset.Levels[level].EnumerateAsync(dataset.Pages, default))
        {
            ObjectEntry held = ObjectEntry.FromBytes(entry.Value.Span);
            Assert.True(held.Summaries.TryGet("key", out ColumnSummary key));
            ranges.Add((key.Min.SignedValue, key.Max.SignedValue));
        }

        return ranges;
    }

    private static bool IsSorted(VortexFile file, string path)
    {
        int index = file.DType.IndexOfField(path);
        return index >= 0
            && file.HasFileStatistics
            && file.FileStatistics.GetField(index).TryGetIsSorted(out bool sorted)
            && sorted;
    }

    /// <summary>Whether an object carries a sorted run, read from its own index directory.</summary>
    private static async Task<bool> HasRunAsync(IObjectStore store, ObjectEntry entry, CancellationToken ct)
    {
        await using ObjectStoreSource bytes = new ObjectStoreSource(store, entry.Key);
        await using VortexFile file = await VortexFile.OpenAsync(bytes, new VortexOpenOptions(), ct);
        IndexDirectory? directory = await file.ReadIndexDirectoryAsync(ct);
        return directory is not null && directory.Entries.Any(index => index.Kind == IndexKinds.SortedRuns);
    }

    private static async Task<List<ObjectEntry>> ObjectsAsync(VortexDataset dataset)
    {
        List<ObjectEntry> entries = [];
        await foreach (PositionedObject held in dataset.WalkAsync(null, 0, long.MaxValue, null, default))
        {
            entries.Add(held.Entry);
        }

        return entries;
    }

    private static Task<List<long>> SortedKeysAsync() => SortedKeysAsync(Rows);

    private static Task<List<long>> SortedKeysAsync(long count)
    {
        List<long> keys = [];
        for (long key = 0; key < count; key++)
        {
            keys.Add(key);
        }

        return Task.FromResult(keys);
    }

    private static async Task<List<long>> KeysAsync(DatasetScanBuilder scan)
    {
        List<long> keys = [];
        await foreach (RecordBatch batch in scan.ExecuteAsync())
        {
            ReadOnlySpan<long> values = batch.Column(0).AsPrimitive<long>().Values;
            for (int row = 0; row < batch.RowCount; row++)
            {
                keys.Add(values[row]);
            }
        }

        return keys;
    }

    private static async Task<List<(long Key, double Measure)>> RowsAsync(DatasetScanBuilder scan)
    {
        List<(long Key, double Measure)> rows = [];
        await foreach (RecordBatch batch in scan.ExecuteAsync())
        {
            ReadOnlySpan<long> keys = batch.Column(0).AsPrimitive<long>().Values;
            ReadOnlySpan<double> measures = batch.Column(1).AsPrimitive<double>().Values;
            for (int row = 0; row < batch.RowCount; row++)
            {
                rows.Add((keys[row], measures[row]));
            }
        }

        return rows;
    }

    private static async Task<List<(long Key, double Measure)>> RowsAsync(ScanBuilder scan)
    {
        List<(long Key, double Measure)> rows = [];
        await foreach (RecordBatch batch in scan.ExecuteAsync())
        {
            ReadOnlySpan<long> keys = batch.Column(0).AsPrimitive<long>().Values;
            ReadOnlySpan<double> measures = batch.Column(1).AsPrimitive<double>().Values;
            for (int row = 0; row < batch.RowCount; row++)
            {
                rows.Add((keys[row], measures[row]));
            }
        }

        return rows;
    }

    private static DType Schema(DTypeArena types) => types.Struct(
        ["key", "measure"],
        [types.Primitive(PType.I64, Nullability.NonNullable), types.Primitive(PType.F64, Nullability.NonNullable)],
        Nullability.NonNullable);

    private static DatasetOptions Clustered(long objectBytes = 1L << 30) =>
        Unclustered() with { Layout = new DatasetLayout { SortKey = [LayoutValue.Column("key")], ObjectBytes = objectBytes } };

    private static DatasetOptions Unclustered() => new DatasetOptions
    {
        Seed = 0xC0A9AC7_5EED,

        // Small blocks, so that the sink's position moves while the object is being written and a
        // roll at the destination's target size is something the merge can actually see; every column
        // chunked with the object, so that the sizes the levels are judged by are those its blocks make.
        ChunkBytes = 0,
        Write = new VortexWriteOptions { RowBlockSize = 64, DataBlockTargetBytes = 512 },
    };

    private static CompactionOptions Options(long target) => new CompactionOptions
    {
        LevelZeroCeiling = 2,
        TargetBytesAtLevelOne = target,
        MaxObjectBytes = 1L << 30,
    };

    /// <summary>The same rows as the four objects, sorted before a byte of them is written.</summary>
    private static async Task<byte[]> SortedFileAsync(DTypeArena types, DType schema)
    {
        System.IO.MemoryStream stream = new System.IO.MemoryStream();
        await using (VortexFileWriter writer = VortexFileWriter.Create(
            new StreamSegmentSink(stream), schema, Clustered().Write))
        {
            await foreach (RecordBatch batch in Ordered(types, schema, 0, Rows))
            {
                await writer.WriteAsync(batch);
            }

            await writer.CompleteAsync();
        }

        return stream.ToArray();
    }

    /// <summary>One object's rows: the keys congruent to <paramref name="residue"/> mod four, shuffled.</summary>
    private static IAsyncEnumerable<RecordBatch> Batches(DTypeArena types, DType schema, int residue)
    {
        long[] keys = new long[PerObject];
        for (int i = 0; i < PerObject; i++)
        {
            keys[i] = ((long)i * Objects) + residue;
        }

        Shuffle(keys, residue + 1);
        return Of(types, schema, keys);
    }

    /// <summary><paramref name="count"/> consecutive keys from <paramref name="from"/>, shuffled.</summary>
    private static IAsyncEnumerable<RecordBatch> Shuffled(
        DTypeArena types, DType schema, long from, int count, int seed)
    {
        long[] keys = new long[count];
        for (int i = 0; i < count; i++)
        {
            keys[i] = from + i;
        }

        Shuffle(keys, seed);
        return Of(types, schema, keys);
    }

    /// <summary><paramref name="count"/> consecutive keys from <paramref name="from"/>, in order.</summary>
    private static IAsyncEnumerable<RecordBatch> Ordered(DTypeArena types, DType schema, long from, int count)
    {
        long[] keys = new long[count];
        for (int i = 0; i < count; i++)
        {
            keys[i] = from + i;
        }

        return Of(types, schema, keys);
    }

    /// <summary>A fixed shuffle: the same every run, and nothing like the file order.</summary>
    private static void Shuffle(long[] keys, int seed)
    {
        Random random = new Random(seed);
        for (int i = keys.Length - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (keys[i], keys[j]) = (keys[j], keys[i]);
        }
    }

    private static async IAsyncEnumerable<RecordBatch> Of(DTypeArena types, DType schema, long[] keys)
    {
        const int size = 125;
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType f64 = types.Primitive(PType.F64, Nullability.NonNullable);
        for (int start = 0; start < keys.Length; start += size)
        {
            int count = Math.Min(size, keys.Length - start);
            CanonicalArena arena = new CanonicalArena();
            VortexBuffer keyBuffer = arena.Allocate(count * sizeof(long), sizeof(long), out Span<byte> keyBytes);
            VortexBuffer measures = arena.Allocate(count * sizeof(double), sizeof(double), out Span<byte> measureBytes);
            Span<long> keyValues = MemoryMarshal.Cast<byte, long>(keyBytes);
            Span<double> measureValues = MemoryMarshal.Cast<byte, double>(measureBytes);
            for (int row = 0; row < count; row++)
            {
                keyValues[row] = keys[start + row];
                measureValues[row] = keys[start + row] / 4.0;
            }

            int keyNode = arena.AddPrimitive(i64, count, Validity.NonNullable, PType.I64, keyBuffer);
            int measureNode = arena.AddPrimitive(f64, count, Validity.NonNullable, PType.F64, measures);
            int root = arena.AddStruct(schema, count, Validity.NonNullable, [keyNode, measureNode]);
            using RecordBatch batch = new RecordBatch(arena, root, start);
            yield return batch;
            await Task.CompletedTask;
        }
    }
}
