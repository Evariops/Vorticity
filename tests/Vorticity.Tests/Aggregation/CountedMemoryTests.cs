using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>It reads the whole heap of the process: nothing else runs beside it.</summary>
[CollectionDefinition(nameof(CountedMemoryCollection), DisableParallelization = true)]
public sealed class CountedMemoryCollection;

/// <summary>
/// What a question holds of the heap, whether a budget counts it or not: a budget holds only what is counted under it, and a
/// sort's cursors, its writer's buffers and the texts of chosen rows were not, ten times a small budget of them.
/// </summary>
[Collection(nameof(CountedMemoryCollection))]
[Trait("Category", "RunsAlone")]
public sealed class CountedMemoryTests(MemoryWallTests.Files files) : IClassFixture<MemoryWallTests.Files>
{
    private const int BudgetMebibytes = 4;

    /// <summary>What a question of the wall may hold of the heap in all: its budget, and as much again twice, where it held 38 MiB.</summary>
    private const int MostMebibytes = 3 * BudgetMebibytes;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AQuestionHoldsNoMoreOfTheHeapThanAFewTimesASmallBudget()
    {
        // The tests shuffle a copy of every result's order, which a question outside them does not make.
        bool shuffled = AggregationPlan.ShuffledOrder;
        BlockPool.IBlockWatch? watched = BlockPool.Watch;
        AggregationPlan.ShuffledOrder = false;
        List<string> past = [];
        try
        {
            foreach ((string question, Func<VortexFile, Task<long>> ask) in MemoryWallTests.s_questions)
            {
                long most = await PeakAsync(ask);
                TestContext.Current.TestOutputHelper?.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{most >> 10,8} KiB  {question}"));
                if (most > (long)MostMebibytes << 20)
                {
                    past.Add(string.Create(CultureInfo.InvariantCulture, $"{question}: {most >> 10} KiB"));
                }
            }
        }
        finally
        {
            BlockPool.Watch = watched;
            AggregationPlan.ShuffledOrder = shuffled;
        }

        Assert.True(past.Count == 0, $"Past {MostMebibytes} MiB under a budget of {BudgetMebibytes}: {string.Join("; ", past)}");
    }

    /// <summary>The most bytes of the heap <paramref name="ask"/> held at once, those the pools keep for the next question aside.</summary>
    private async Task<long> PeakAsync(Func<VortexFile, Task<long>> ask)
    {
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = 1;
            options.MemoryBudget = new QueryMemoryBudget(BudgetMebibytes << 20);
        });
        await using VortexFile file = await session.OpenAsync(files.ManyPath, cancellationToken: Ct);
        _ = HeldMemory.GiveBack(long.MaxValue);
        Reader reader = new Reader();
        BlockPool.Watch = reader;
        _ = await ask(file);
        BlockPool.Watch = null;
        return reader.Most;
    }

    /// <summary>Reads the heap, once collected, as the question rents a block of the pool, sixty times a second at most.</summary>
    private sealed class Reader : BlockPool.IBlockWatch
    {
        private readonly long _before = Live();
        private long _last = Stopwatch.GetTimestamp();
        private long _most;

        internal long Most => Volatile.Read(ref _most);

        public void Rented(BlockOwner owner)
        {
            long last = Volatile.Read(ref _last);
            if (Stopwatch.GetElapsedTime(last).TotalMilliseconds < 16 || Interlocked.CompareExchange(ref _last, long.MaxValue, last) != last)
            {
                return;
            }

            _most = Math.Max(_most, Live() - _before);
            Volatile.Write(ref _last, Stopwatch.GetTimestamp());
        }

        public void Released(BlockOwner owner)
        {
        }

        private static long Live()
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GCMemoryInfo heap = GC.GetGCMemoryInfo(GCKind.FullBlocking);
            return heap.HeapSizeBytes - heap.FragmentedBytes - HeldMemory.TotalBytes();
        }
    }
}
