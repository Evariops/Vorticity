using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The memory a query holds, under its session's budget: a group by past it
/// fails with a <see cref="VortexMemoryException"/> that names it, and gives back everything it held,
/// at one lane and at fourteen; under it, it runs and gives its memory back when its groups are merged;
/// sessions that share a budget share its ceiling.
/// </summary>
public sealed partial class QueryMemoryTests
{
    private const int Rows = 400_000;

    /// <summary>
    /// A question alone cuts its work by its budget's ceiling; beside others that hold memory under it, by as much of it as each
    /// of them, or of the process's when that leaves less; and by what it holds already.
    /// </summary>
    [Fact]
    public void AQuestionCutsItsWorkByItsShareOfTheBudget()
    {
        QueryMemoryBudget process = new QueryMemoryBudget(64L << 20) { BoundsAsProcess = true };
        QueryMemoryBudget budget = new QueryMemoryBudget(32L << 20, process);
        using QueryMemory one = new QueryMemory(budget);
        Assert.Equal(32L << 20, one.Share);
        Assert.Equal(32L << 20, one.Room);
        Assert.Equal(2L << 20, one.BatchBytes);
        using (QueryMemory second = new QueryMemory(budget))
        {
            Assert.Equal(16L << 20, one.Share);
            Assert.True(one.TryGrow(12L << 20));
            Assert.Equal(4L << 20, one.Room);
            Assert.Equal(16L << 20, second.Room);
            Assert.True(one.TryGrow(4L << 20));
            Assert.Equal(1L << 20, one.Room);
            Assert.Equal(1L << 20, one.BatchBytes);
        }

        QueryMemory[] beside = [.. Enumerable.Range(0, 7).Select(_ => new QueryMemory(process))];
        Assert.Equal(8L << 20, one.Share);
        Array.ForEach(beside, static memory => memory.Dispose());
        Assert.Equal(32L << 20, one.Share);
    }

    [Fact]
    public void WhatAnOwnerKeepsForAQueryIsMadeOnceAndIsTheOwnersAlone()
    {
        // The layout of a group by's tuples is kept this way, the same for each lane of a run, where a weak table keyed by
        // the run made a finalizable container a plan.
        using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(1 << 20));
        object first = new object();
        object second = new object();
        object third = new object();
        int made = 0;
        Func<object, QueryMemory, object> make = (owner, kept) =>
        {
            made++;
            Assert.Same(memory, kept);
            return new List<object> { owner };
        };

        object ofFirst = memory.StateOf(first, make);
        object ofSecond = memory.StateOf(second, make);
        object ofThird = memory.StateOf(third, make);
        Assert.Same(ofFirst, memory.StateOf(first, make));
        Assert.Same(ofSecond, memory.StateOf(second, make));
        Assert.Same(ofThird, memory.StateOf(third, make));
        Assert.Equal(3, made);
        Assert.Same(first, ((List<object>)ofFirst)[0]);
        Assert.Same(second, ((List<object>)ofSecond)[0]);
        Assert.Same(third, ((List<object>)ofThird)[0]);

        // Each query its own.
        using QueryMemory other = new QueryMemory(new QueryMemoryBudget(1 << 20));
        Func<object, QueryMemory, object> makeOther = (owner, kept) =>
        {
            made++;
            return new List<object> { owner };
        };
        Assert.NotSame(ofFirst, other.StateOf(first, makeOther));
        Assert.Equal(4, made);
    }

    /// <summary>
    /// A query gives back what it holds at most: past that, the bytes were given back already, and the budget keeps
    /// counting what the query holds. The core's small batch, under a page, is neither counted when it is rented nor when
    /// it is dropped; given back all the same, a core under pressure gave back half a megabyte more than it held.
    /// </summary>
    [Fact]
    public void AQueryGivesBackNoMoreThanItHolds()
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(1 << 20);
        using QueryMemory memory = new QueryMemory(budget);
        Assert.True(memory.TryGrow(10_000));
        memory.Shrink(4_000);
        memory.Shrink(10_000);
        Assert.Equal(0, memory.Held);
        Assert.Equal(0, budget.ReservedBytes);
        Assert.Equal(4_000, memory.Overdraft);

        using QueryMemory core = new QueryMemory(budget);
        TableArrays account = TableArrays.OfCore(core);
        Block<ulong> small = account.Rent<ulong>(255, zeroed: false, overdraw: true);
        Block<ulong> large = account.Rent<ulong>(1_024, zeroed: false, overdraw: true);
        Assert.Equal(8_192, core.Held);
        account.Drop(small);
        account.Drop(large);
        Assert.Equal(0, core.Held);
        Assert.Equal(0, core.Overdraft);
        Assert.Equal(0, budget.ReservedBytes);
    }

    /// <summary>A group by that has nothing to write aside, alone under its budget: past it rather than failed, the process having the room.</summary>
    [Fact]
    public async Task AGroupByThatCannotSpillGoesPastItsBudgetAlone()
    {
        string path = await WriteAsync();
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(2 << 20);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 1;
                options.MemoryBudget = budget;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Aggregation<long> sums = file.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Sum(x => x.Value));
            sums.Plan.CoreSpills = false;
            sums.Plan.LanesSpill = false;
            Assert.Equal(Keys, (await sums.ToListAsync(Ct)).Count);
            Assert.True(budget.PeakBytes > budget.CeilingBytes);
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(14)]
    public async Task AGroupByPastTheProcessFailsAndGivesEverythingBack(int degree)
    {
        string path = await WriteAsync();
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(2 << 20) { BoundsAsProcess = true };
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);

            // The refusal the spill otherwise replaces (SpillTests): the spill switched off, and the core under pressure, which
            // delivers its parts one at a time and may end without ever holding every group.
            Aggregation<long> sums = file.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Sum(x => x.Value));
            sums.Plan.CoreUnderPressure = false;
            sums.Plan.CoreSpills = false;
            sums.Plan.LanesSpill = false;
            VortexMemoryException failure = await Assert.ThrowsAsync<VortexMemoryException>(async () => await sums.ToListAsync(Ct));

            Assert.Contains("group by", failure.Message, StringComparison.Ordinal);
            Assert.Contains("2,097,152", failure.Message, StringComparison.Ordinal);
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(14)]
    public async Task ADistinctCountPastItsBudgetSpillsAndGivesEverythingBack(int degree)
    {
        // Its values go to the scratch and come back part by part (LaneSpillTests); a scratch it cannot
        // write is the refusal.
        string path = await WriteAsync();
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(1 << 20);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Assert.Equal(Keys, await file.Scan<Row>().CountDistinctAsync(r => r.Key, Ct));
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(14)]
    public async Task AGroupByUnderItsBudgetRunsAndGivesItBack(int degree)
    {
        string path = await WriteAsync();
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(1L << 30);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            List<long> counts = await file.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Count()).ToListAsync(Ct);
            Assert.Equal(Keys, counts.Count);
            Assert.Equal(Rows, counts.Sum());
            Assert.Equal(Keys, await file.Scan<Row>().CountDistinctAsync(r => r.Key, Ct));
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void ASmallQueryBesideABigOneKeepsItsShare()
    {
        // Two queries under 64 MiB, a share of 32 each once the budget is seven eighths full (56 MiB):
        // the big one may grow past its share below that threshold, not past it, where its lanes turn to
        // the core first; the small one may grow within its share. A reservation itself is never refused
        // for the share: without a way to give memory back, the refusal would fail a query that fits.
        const long MiB = 1 << 20;
        QueryMemoryBudget budget = new QueryMemoryBudget(64 * MiB);
        QueryMemory big = new QueryMemory(budget);
        QueryMemory small = new QueryMemory(budget);
        Assert.Equal(2, budget.ActiveQueries);
        Assert.True(big.TryGrow(40 * MiB));
        Assert.True(big.CanGrow(10 * MiB));
        Assert.True(big.TryGrow(10 * MiB));
        Assert.False(big.CanGrow(8 * MiB));
        Assert.True(small.CanGrow(8 * MiB));
        Assert.True(small.TryGrow(8 * MiB));
        Assert.Equal(58 * MiB, budget.ReservedBytes);

        // Alone again, the big one's share is the whole ceiling.
        small.Dispose();
        Assert.Equal(1, budget.ActiveQueries);
        Assert.True(big.CanGrow(6 * MiB));
        Assert.True(big.TryGrow(6 * MiB));
        big.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
        Assert.Equal(0, budget.ActiveQueries);
    }

    /// <summary>
    /// The lanes of a big query passed the ceiling: a small one still takes what its steps cannot do without, up to its part
    /// of the eighth kept for the queries within their share, 64 MiB / 8 / 2. A thousand groups to order failed on 4 KiB.
    /// </summary>
    [Fact]
    public void ASmallQueryKeepsItsPartWhenABigOnePassedTheCeiling()
    {
        const int MiB = 1 << 20;
        QueryMemoryBudget budget = new QueryMemoryBudget(64 * MiB);
        QueryMemory big = new QueryMemory(budget);
        QueryMemory small = new QueryMemory(budget);
        Assert.True(big.TryGrow(60 * MiB));
        big.Force(10 * MiB);

        // A step with a way of its own is refused, and takes it.
        Assert.False(small.TryGrow(MiB));
        Assert.False(Blocks.TryRent(small, MiB, out Block<byte> _));

        // A step without one is granted, to the last byte of the part and no further.
        Block<byte> block = Blocks.Rent<byte>(small, MiB, "test");
        Assert.True(small.TryGrowNeeded(MiB));
        Assert.True(small.TryGrowNeeded(2 * MiB));
        Assert.Equal(4 * MiB, small.Held);
        Assert.Equal(74 * MiB, budget.ReservedBytes);
        Assert.False(small.TryGrowNeeded(1));
        Assert.Throws<VortexMemoryException>(() => Blocks.Rent<byte>(small, MiB, "test"));

        // The big one holds more than its part: nothing more past the ceiling.
        Assert.False(big.TryGrowNeeded(1));
        Blocks.Return(small, block);
        Assert.Equal(3 * MiB, small.Held);
        small.Dispose();

        // Alone, a query has the whole ceiling, which no other took.
        using QueryMemory alone = new QueryMemory(new QueryMemoryBudget(64 * MiB));
        Assert.True(alone.TryGrow(64 * MiB));
        Assert.False(alone.TryGrowNeeded(1));
        big.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
        Assert.Equal(0, budget.ActiveQueries);
    }

    [Fact]
    public async Task AMergeKeepsTheRoomItReservedUntilItEnds()
    {
        // The table the retired lanes share reserves what a merge grows it by before the merge starts:
        // the merge's arrays come out of it, and what its tables give back meanwhile stays with it, so
        // the other lanes, which go on folding, cannot take that room. Checked and not reserved, the room
        // went to them, and the merge's doubling went past the budget: 8 % past it on CI, a distinct count
        // at four lanes under a tenth of what one lane holds alone.
        const long MiB = 1 << 20;
        QueryMemoryBudget budget = new QueryMemoryBudget(8 * MiB);
        using (QueryMemory memory = new QueryMemory(budget))
        {
            TableArrays shared = new TableArrays(memory);
            Assert.False(await shared.ReserveAheadAsync(9 * MiB, null, Ct));
            Assert.Equal(0, memory.Held);
            Assert.True(await shared.ReserveAheadAsync(6 * MiB, null, Ct));

            // A table of the merge doubles: its new block from the reservation, its old one back to it.
            Block<long> table = shared.Rent<long>(64 * 1024, zeroed: false);
            TableArrays.Resize(shared, ref table, 128 * 1024);
            Assert.Equal(6 * MiB, memory.Held);
            Assert.False(memory.TryGrow(3 * MiB));

            // What the merge made apart from its blocks, its sketches, comes out of the reservation too: no more than is left.
            Assert.Equal(2 * MiB, shared.TakeAhead(2 * MiB));
            Assert.Equal(3 * MiB, shared.TakeAhead(9 * MiB));
            Assert.Equal(6 * MiB, memory.Held);
            Assert.False(memory.TryGrow(3 * MiB));
            memory.Shrink(3 * MiB);

            // The merge over, what it did not use is given back, and what its table holds stays.
            Assert.True(await shared.ReserveAheadAsync(2 * MiB, null, Ct));
            shared.GiveBackAhead();
            Assert.Equal(3 * MiB, memory.Held);
            Assert.Equal(0, shared.TakeAhead(1));
            Assert.True(memory.TryGrow(3 * MiB));
            memory.Shrink(5 * MiB);
            shared.LetGo();
        }

        Assert.Equal(0, budget.ReservedBytes);
        Assert.Equal(6 * MiB, budget.PeakBytes);
    }

    /// <summary>A merge waits for the room another lane folds a batch by, until that batch is done, and is told no at once where the budget has none.</summary>
    [Fact]
    public async Task AMergeWaitsForTheRoomALaneFoldsBy()
    {
        const long MiB = 1 << 20;
        QueryMemoryBudget budget = new QueryMemoryBudget(8 * MiB);
        using (QueryMemory memory = new QueryMemory(budget))
        {
            using MemoryStep folding = memory.Step();
            using MemoryStep merging = memory.Step();
            TableArrays shared = new TableArrays(memory);
            Assert.True(folding.Sees(4 * MiB));
            Assert.False(await shared.ReserveAheadAsync(9 * MiB, merging, Ct));
            Task<bool> reserving = shared.ReserveAheadAsync(6 * MiB, merging, Ct).AsTask();
            Assert.False(reserving.IsCompleted, "the merge took the room a lane folds by");
            Assert.Equal(0, memory.Held);
            folding.GiveBackAhead();
            Assert.True(await reserving.WaitAsync(Eventually.Patience, Ct));
            Assert.Equal(6 * MiB, memory.Held);
            shared.GiveBackAhead();
        }

        Assert.Equal(0, budget.ReservedBytes);
        Assert.Equal(6 * MiB, budget.PeakBytes);
    }

    [Fact]
    public async Task AThousandQueriesLeaveTheirBudgetsAtZero()
    {
        const int rows = 20_000;
        Row[] data = new Row[rows];
        for (int row = 0; row < rows; row++)
        {
            data[row] = new Row((int)(((ulong)row * 0x9E37_79B9_7F4A_7C15UL >> 24) % 5_000), row % 100);
        }

        string path = Path.Combine(AppContext.BaseDirectory, "query-memory", $"small-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path))
        {
            await writer.WriteAsync<Row>(data, Ct);
            await writer.CompleteAsync(Ct);
        }

        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(1L << 30);
            QueryMemoryBudget tiny = new QueryMemoryBudget(1 << 16);
            QueryMemoryBudget process = new QueryMemoryBudget(1 << 16) { BoundsAsProcess = true };
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 4;
                options.MemoryBudget = budget;
            });

            await using VortexSession spilling = VortexSession.Create(options => options.MemoryBudget = tiny);
            await using VortexSession refusing = VortexSession.Create(options => options.MemoryBudget = process);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            await using VortexFile spilled = await spilling.OpenAsync(path, cancellationToken: Ct);
            await using VortexFile refused = await refusing.OpenAsync(path, cancellationToken: Ct);
            int failures = 0;
            for (int query = 0; query < 1_000; query++)
            {
                switch (query % 5)
                {
                    case 0:
                        Assert.Equal(5_000, (await file.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Sum(x => x.Value)).ToListAsync(Ct)).Count);
                        break;
                    case 1:
                        Assert.Equal(10, (await file.Scan<Row>().GroupBy(r => r.Key).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(10).Select(g => g.Key).ToListAsync(Ct)).Count);
                        break;
                    case 2:
                        Assert.Equal(5_000, await file.Scan<Row>().CountDistinctAsync(r => r.Key, Ct));
                        break;
                    case 3:
                        Assert.Equal(100, (await file.Scan<Row>().Select(r => r.Value).Distinct().ToListAsync(Ct)).Count);
                        break;
                    default:
                        Assert.Equal(5_000, (await file.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Last().Value).ToListAsync(Ct)).Count);
                        break;
                }

                if (query % 10 == 0)
                {
                    // Every tenth, a query a process of that size refuses, the spill switched off: everything it took
                    // given back; and the same query spilling under a budget of it, exact.
                    Aggregation<long> counts = refused.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Count());
                    counts.Plan.CoreSpills = false;
                    counts.Plan.LanesSpill = false;
                    await Assert.ThrowsAsync<VortexMemoryException>(async () => await counts.ToListAsync(Ct));
                    failures++;
                    Assert.Equal(5_000, (await spilled.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Count()).ToListAsync(Ct)).Count);
                }
            }

            Assert.Equal(100, failures);
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Equal(0, tiny.ReservedBytes);
            Assert.Equal(0, process.ReservedBytes);

            // Every query left the queries that share the budgets, answered or failed: no share stays
            // divided by a query gone.
            Assert.Equal(0, budget.ActiveQueries);
            Assert.Equal(0, tiny.ActiveQueries);
            Assert.Equal(0, process.ActiveQueries);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(14)]
    public async Task AStreamAndADistinctGiveBackWhatTheyReserve(int degree)
    {
        // A key the statistics say is sorted: its group by streams, by ranges side by side on several lanes.
        Row[] sorted = new Row[Rows];
        for (int row = 0; row < Rows; row++)
        {
            sorted[row] = new Row(row / 2, row % 100);
        }

        string path = Path.Combine(AppContext.BaseDirectory, "query-memory", $"sorted-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path))
        {
            await writer.WriteAsync<Row>(sorted, Ct);
            await writer.CompleteAsync(Ct);
        }

        string random = await WriteAsync();
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(1L << 30);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            List<long> sums = await file.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Sum(x => x.Value)).ToListAsync(Ct);
            Assert.Equal(Rows / 2, sums.Count);
            Assert.Equal(0, budget.ReservedBytes);

            await using VortexFile shuffled = await session.OpenAsync(random, cancellationToken: Ct);
            Assert.Equal(Keys, (await shuffled.Scan<Row>().Select(r => r.Key).Distinct().ToListAsync(Ct)).Count);
            Assert.Equal(0, budget.ReservedBytes);

            // Past a budget too small for its index, the distinct on the reader's thread writes it to the scratch and reads it
            // back a part at a time; on several lanes, the core spills its parts. Both end exact.
            QueryMemoryBudget small = new QueryMemoryBudget(2 << 20);
            await using VortexSession tight = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = small;
            });

            await using VortexFile again = await tight.OpenAsync(random, cancellationToken: Ct);
            Assert.Equal(Keys, (await again.Scan<Row>().Select(r => r.Key).Distinct().ToListAsync(Ct)).Count);
            Assert.Equal(0, small.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
            System.IO.File.Delete(random);
        }
    }

    [Theory]
    [InlineData(64, 4, 4)]
    [InlineData(20, 4, 1)]
    [InlineData(16, 4, 0)]
    [InlineData(15, 2, 3)]
    [InlineData(5, 1, 2)]
    [InlineData(1, 1, 0)]
    public void AdmissionReservesTheReadsAheadAndDropsThemBeforeTheLanes(int mebibytes, int lanes, int ahead)
    {
        // Lanes of a megabyte of working memory each, over a source that copies splits of a quarter of a
        // megabyte: four splits ahead each of four lanes, their share of sixteen, then one fewer at a time
        // down to none, before the lanes are halved; the lanes left read their share again as far as they
        // fit, two lanes three of their eight under 15 MiB, a lane alone its two past a quarter of the
        // ceiling. A source that reads in place reserves none and reads its share.
        const long Split = 256 * 1024;
        QueryMemoryBudget budget = new QueryMemoryBudget((long)mebibytes << 20);
        using (QueryMemory memory = new QueryMemory(budget))
        {
            int admittedLanes = 4;
            Assert.True(AggregationEngine.TryAdmit(memory, ref admittedLanes, 0, 0, Split, roundTrips: false, out int admitted, out _));
            Assert.Equal(lanes, admittedLanes);
            Assert.Equal(ahead, admitted);
            Assert.Equal(lanes * ((1L << 20) + (ahead * Split)), memory.Held);
        }

        using (QueryMemory memory = new QueryMemory(new QueryMemoryBudget(64L << 20)))
        {
            int admittedLanes = 4;
            Assert.True(AggregationEngine.TryAdmit(memory, ref admittedLanes, 0, 0, splitBytes: 0, roundTrips: false, out int inPlace, out _));
            Assert.Equal(4, admittedLanes);
            Assert.Equal(4, inPlace);
            Assert.Equal(4L << 20, memory.Held);
        }

        Assert.Equal(0, budget.ReservedBytes);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(8)]
    public async Task AStreamUnderABudgetOneLaneFitsEndsExactAtEveryDegree(int times)
    {
        // A sorted key of 40 values, each with 10 000 values of its own: a distinct count by it streams,
        // on several lanes by ranges side by side, each holding every group of its rows until it goes out,
        // which no range can spill. Under a few times what one lane holds, the budget admits one lane, which
        // streams its groups out as they close, or a few ranges; a set the stream takes from a range moves
        // from one count to the other, and once a range is refused, the rest of the rows stream on one
        // lane. Under two and three times, the ranges failed; the query ends exact.
        Row[] rows = new Row[Rows];
        for (int row = 0; row < Rows; row++)
        {
            rows[row] = new Row(row / 10_000, row);
        }

        string path = Path.Combine(AppContext.BaseDirectory, "query-memory", $"days-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path))
        {
            await writer.WriteAsync<Row>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        try
        {
            long alone = 0;
            foreach (int degree in new[] { 1, 14 })
            {
                QueryMemoryBudget budget = new QueryMemoryBudget(degree == 1 ? 1L << 30 : times * alone);
                await using VortexSession session = VortexSession.Create(options =>
                {
                    options.MaxDegreeOfParallelism = degree;
                    options.MemoryBudget = budget;
                });

                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                List<KeyCount> counts = await file.Scan<Row>().GroupBy(r => r.Key).Select(g => (g.Key, g.CountDistinct(x => x.Value))).As<KeyCount>().ToRecordsAsync(Ct).ToListAsync(Ct);
                Assert.Equal(Enumerable.Range(0, Rows / 10_000).Select(k => new KeyCount(k, 10_000)), counts);
                Assert.True(budget.PeakBytes <= budget.CeilingBytes * 106 / 100, $"peak {budget.PeakBytes:N0} of {budget.CeilingBytes:N0}");
                Assert.Equal(0, budget.ReservedBytes);
                alone = budget.PeakBytes;
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(14)]
    public async Task EveryTableAnAccountGrowsGivesBackWhatItReserved(int degree)
    {
        const int rows = 200_000;
        Wide[] data = new Wide[rows];
        for (int row = 0; row < rows; row++)
        {
            data[row] = new Wide(row % 50_000, row % 7, row % 100, $"n{row % 50_000}", row % 3, row % 5, row % 11, (short)(row % 13), row % 2 == 0);
        }

        string path = Path.Combine(AppContext.BaseDirectory, "query-memory", $"wide-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Wide>(path))
        {
            await writer.WriteAsync<Wide>(data, Ct);
            await writer.CompleteAsync(Ct);
        }

        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(1L << 30);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);

            // A text key; a key of two columns; one of five, its numbers packed into a word; one of nine,
            // encoded into bytes.
            Assert.Equal(50_000, (await file.Scan<Wide>().GroupBy(r => r.Name).Select(g => g.Count()).ToListAsync(Ct)).Count);
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Equal(data.Select(r => (r.Key, r.Other)).Distinct().Count(), (await file.Scan<Wide>().GroupBy(r => (r.Key, r.Other)).Select(g => g.Count()).ToListAsync(Ct)).Count);
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Equal(
                data.Select(r => (r.Key, r.Other, r.Value, r.Name, r.Extra)).Distinct().Count(),
                (await file.Scan<Wide>().GroupBy(r => (r.Key, r.Other, r.Value, r.Name, r.Extra)).Select(g => g.Count()).ToListAsync(Ct)).Count);
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Equal(
                data.Select(r => (r.Key, r.Other, r.Value, r.Name, r.Extra, r.Fourth, r.Fifth, r.Tiny, r.Even)).Distinct().Count(),
                (await file.Scan<Wide>().GroupBy(r => (r.Key, r.Other, r.Value, r.Name, r.Extra, r.Fourth, r.Fifth, r.Tiny, r.Even)).Select(g => g.Count()).ToListAsync(Ct)).Count);
            Assert.Equal(0, budget.ReservedBytes);

            // A text's extreme, and distinct counts of a text and of an integer.
            List<string?> largest = await file.Scan<Wide>().GroupBy(r => r.Other).OrderBy(g => g.Key).Select(g => g.Max(x => x.Name)).ToListAsync(Ct);
            Assert.Equal(data.GroupBy(r => r.Other).OrderBy(g => g.Key).Select(g => g.Select(x => x.Name).Max(StringComparer.Ordinal)), largest);
            Assert.Equal(0, budget.ReservedBytes);
            List<long> names = await file.Scan<Wide>().GroupBy(r => r.Other).OrderBy(g => g.Key).Select(g => g.CountDistinct(x => x.Name)).ToListAsync(Ct);
            Assert.Equal(data.GroupBy(r => r.Other).OrderBy(g => g.Key).Select(g => (long)g.Select(x => x.Name).Distinct().Count()), names);
            Assert.Equal(0, budget.ReservedBytes);
            List<long> keys = await file.Scan<Wide>().GroupBy(r => r.Other).OrderBy(g => g.Key).Select(g => g.CountDistinct(x => x.Key)).ToListAsync(Ct);
            Assert.Equal(data.GroupBy(r => r.Other).OrderBy(g => g.Key).Select(g => (long)g.Select(x => x.Key).Distinct().Count()), keys);
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(14)]
    public async Task AnOrderATopAndAFetchGiveBackWhatTheyReserve(int degree)
    {
        string path = await WriteAsync();
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(1L << 30);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);

            // The groups in order, all of them, then their top: the sort's scratch and the order delivered.
            List<int> ordered = await file.Scan<Row>().GroupBy(r => r.Key).OrderByDescending(g => g.Sum(x => x.Value)).ThenBy(g => g.Key).Select(g => g.Key).ToListAsync(Ct);
            Assert.Equal(Keys, ordered.Count);
            Assert.Equal(0, budget.ReservedBytes);
            List<int> top = await file.Scan<Row>().GroupBy(r => r.Key).OrderByDescending(g => g.Sum(x => x.Value)).ThenBy(g => g.Key).Take(10).Select(g => g.Key).ToListAsync(Ct);
            Assert.Equal(ordered.Take(10), top);
            Assert.Equal(0, budget.ReservedBytes);

            // A row each group chose, fetched once the groups are known.
            List<long> lasts = await file.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Last().Value).ToListAsync(Ct);
            Assert.Equal(Keys, lasts.Count);
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task AQueryItsBudgetCannotGiveEveryLaneStartsOnFewer()
    {
        string path = await WriteAsync();
        try
        {
            // A lane's working memory is a megabyte: eight grant seven lanes of fourteen, and their few tables.
            QueryMemoryBudget budget = new QueryMemoryBudget(8 << 20);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 14;
                options.MemoryBudget = budget;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Aggregation<long> counts = file.Scan<Row>().GroupBy(r => r.Value).Select(g => g.Count());
            List<long> answered = await counts.ToListAsync(Ct);
            Assert.Equal(100, answered.Count);
            Assert.Equal(Rows, answered.Sum());

            int lanes = ((AggregationQuery)counts.Query).Plan.LastRun!.Lanes.Length;
            Assert.True(lanes is > 1 and < 14, $"{lanes} lanes");
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task ATableReservesWhatItHoldsNotTwice()
    {
        string path = await WriteAsync();
        try
        {
            // What the groups hold, under a budget that grants it all.
            long state;
            await using (VortexSession wide = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 1;
                options.MemoryBudget = new QueryMemoryBudget(1L << 30);
            }))
            {
                await using VortexFile file = await wide.OpenAsync(path, cancellationToken: Ct);
                Aggregation<long> sums = file.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Sum(x => x.Value));
                Assert.Equal(Keys, (await sums.ToListAsync(Ct)).Count);
                state = ((AggregationQuery)sums.Query).Plan.LastRun!.StateBytes;
            }

            // Its arrays reserved as they come, the old ones beside the new only for the copy: under the
            // twice its groups hold that a reading after each batch reserved.
            QueryMemoryBudget budget = new QueryMemoryBudget((state * 7 / 4) + (2 << 20));
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 1;
                options.MemoryBudget = budget;
            });

            await using VortexFile again = await session.OpenAsync(path, cancellationToken: Ct);
            Assert.Equal(Keys, (await again.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Sum(x => x.Value)).ToListAsync(Ct)).Count);
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task AResultHoldsItsMemoryUntilItIsDelivered()
    {
        string path = await WriteAsync();
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(1L << 30);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 4;
                options.MemoryBudget = budget;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Aggregation<long> counts = file.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Count());
            await using (ValueEnumerator<long> read = counts.GetAsyncEnumerator(Ct))
            {
                // The first group read, the others are still held: the result counts until it is let go.
                Assert.True(await read.MoveNextAsync());
                Assert.True(budget.ReservedBytes > 0);
            }

            Assert.Equal(0, budget.ReservedBytes);
            Assert.Equal(Keys, (await file.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Count()).ToListAsync(Ct)).Count);
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// Lanes that each number the key's whole span are merged a run of it at a time, and the workers build every run ahead
    /// of a reader that stopped at the first group, then let the lanes' tables go: the batches still to read count until
    /// they are read, the eight bytes of a count each.
    /// </summary>
    [Fact]
    public async Task TheBatchesBuiltAheadOfTheReaderCountUntilTheyAreRead()
    {
        const int Met = 200_000;
        string path = await WriteAsync(row => (int)(row * 7_919L % Met), 4 * Met);
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(1L << 30);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 4;
                options.MemoryBudget = budget;
            });

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Aggregation<long> counts = file.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Count());
            await using ValueEnumerator<long> read = counts.GetAsyncEnumerator(Ct);
            Assert.True(await read.MoveNextAsync());

            // Under a lane's table, a count and a bit for each value: the tables are gone, and the batches alone are left.
            Assert.True(await Eventually.HoldsAsync(() => budget.ReservedBytes <= Met * (long)sizeof(long), Ct));
            long waiting = budget.ReservedBytes;
            Assert.True(waiting >= (Met - (1 << 16)) * (long)sizeof(long), $"{waiting:N0} bytes reserved");

            int groups = 1;
            while (await read.MoveNextAsync())
            {
                groups++;
            }

            Assert.Equal(Met, groups);
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task SessionsThatShareABudgetShareItsCeiling()
    {
        string path = await WriteAsync();
        try
        {
            // Two sessions, one budget: their queries side by side, then a query each, sequentially.
            QueryMemoryBudget budget = new QueryMemoryBudget(1L << 30);
            await using VortexSession first = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 4;
                options.MemoryBudget = budget;
            });

            await using VortexSession second = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 4;
                options.MemoryBudget = budget;
            });

            await using VortexFile a = await first.OpenAsync(path, cancellationToken: Ct);
            await using VortexFile b = await second.OpenAsync(path, cancellationToken: Ct);
            long[] counts = await Task.WhenAll(
                Task.Run(async () => (long)(await a.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Count()).ToListAsync(Ct)).Count, Ct),
                Task.Run(async () => (long)(await b.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Count()).ToListAsync(Ct)).Count, Ct));
            Assert.Equal([Keys, Keys], counts);
            Assert.Equal(0, budget.ReservedBytes);

            // As a process too small for either query, the spill switched off: each fails apart, and the budget is
            // whole after both.
            QueryMemoryBudget small = new QueryMemoryBudget(1 << 20) { BoundsAsProcess = true };
            await using VortexSession third = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 1;
                options.MemoryBudget = small;
            });

            await using VortexFile c = await third.OpenAsync(path, cancellationToken: Ct);
            for (int query = 0; query < 2; query++)
            {
                Aggregation<long> counted = c.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Count());
                counted.Plan.CoreSpills = false;
                counted.Plan.LanesSpill = false;
                await Assert.ThrowsAsync<VortexMemoryException>(async () => await counted.ToListAsync(Ct));
            }

            Assert.Equal(0, small.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void ABudgetTakesAPositiveCeiling()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new QueryMemoryBudget(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new QueryMemoryBudget(-1));
        Assert.Equal(1L << 20, new QueryMemoryBudget(1 << 20).CeilingBytes);
    }

    /// <summary>The distinct keys of the rows: three hundred thousand, past a megabyte or two of any table.</summary>
    private const int Keys = 300_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every key once in the first rows, then keys at random among them.</summary>
    private static Task<string> WriteAsync() =>
        WriteAsync(row => row < Keys ? row : (int)(((ulong)row * 0x9E37_79B9_7F4A_7C15UL >> 24) % Keys), Rows);

    private static async Task<string> WriteAsync(Func<int, int> keyOf, int count)
    {
        Row[] rows = new Row[count];
        for (int row = 0; row < count; row++)
        {
            rows[row] = new Row(keyOf(row), row % 100);
        }

        string directory = Path.Combine(AppContext.BaseDirectory, "query-memory");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"rows-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path))
        {
            await writer.WriteAsync<Row>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        return path;
    }

    [VortexRecord]
    public partial record struct Row(int Key, long Value);

    [VortexRecord]
    public partial record struct KeyCount(int Key, long Count);

    [VortexRecord]
    public partial record struct Wide(int Key, int Other, long Value, string Name, int Extra, int Fourth, int Fifth, short Tiny, bool Even);
}
