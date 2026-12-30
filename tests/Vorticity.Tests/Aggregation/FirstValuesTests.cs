// The first values of a group, which a quantile and an approximate distinct count keep themselves, in line or in a cell,
// rather than in a sketch of the group's own: against the sketches fed the same values, through a step, a merge, a move, a spill and a stream's keep.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed class FirstValuesTests
{
    private const int Bits = 6;
    private const int Groups = 400;

    /// <summary>The bytes the slots count for a sketch itself are those the runtime allocates for one.</summary>
    [Fact]
    public void ASketchIsCountedForWhatItIs()
    {
        Assert.InRange(Allocated(static () => new QuantileSketch(Bits)), QuantileSketch.ObjectBytes * 0.8, QuantileSketch.ObjectBytes * 1.2);
        Assert.InRange(Allocated(static () => new CardinalitySketch()), CardinalitySketch.ObjectBytes * 0.8, CardinalitySketch.ObjectBytes * 1.2);
    }

    /// <summary>A quantile's groups of eight values or fewer have no sketch, and every group's state is that of a sketch of its values.</summary>
    [Fact]
    public void AQuantilesFirstValuesAreThoseOfItsSketch() => Same(
        static () => new DistributionSlot<double, double?>(Bits, static s => s?.Quantile(0.9), accounted: true),
        static values =>
        {
            QuantileSketch sketch = new QuantileSketch(Bits);
            foreach (double value in values)
            {
                sketch.Add(value);
            }

            return (sketch, sketch.Quantile(0.9));
        },
        static values => values.Count <= 8);

    /// <summary>A distinct count's groups of 64 distinct values or fewer have no sketch, and every group's state is that of a sketch of its values.</summary>
    [Fact]
    public void ADistinctCountsFirstHashesAreThoseOfItsSketch() => Same(
        static () => new FixedCardinalitySlot<double>(StorageKind.Primitive),
        static values =>
        {
            CardinalitySketch sketch = new CardinalitySketch();
            foreach (double value in values)
            {
                sketch.Add(CardinalitySlot.Hash(BitConverter.GetBytes(value == 0 ? 0.0 : value)));
            }

            return (sketch, sketch.Estimate());
        },
        static values => values.Distinct().Count() <= CardinalitySketch.ExactLimit);

    /// <summary>
    /// A distinct count of thousands of groups of 5 to 64 values each makes no object of a group's own, and takes its
    /// blocks back from the pool: a sketch and its arrays each was 200 to 1 200 bytes a group for the collector to follow and to free.
    /// </summary>
    [Theory]
    [InlineData(6)]
    [InlineData(40)]
    public void GroupsOfAFewValuesMakeNoObjectOfTheirOwn(int each)
    {
        const int Many = 20_000;
        using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(256 << 20));
        List<double>[] rows = [.. Enumerable.Range(0, Many).Select(g => (List<double>)[.. Enumerable.Range(0, each).Select(i => (g * 100.0) + i)])];
        const long Allowed = Many * 32;
        long least = long.MaxValue;

        // The blocks the pool does not have, which the tests beside this one take from it or have it let go of: round after
        // round until it has them.
        for (int round = 0; round < 5 || (round < 50 && least > Allowed); round++)
        {
            TableArrays account = new TableArrays(memory);
            FixedCardinalitySlot<double> slot = new FixedCardinalitySlot<double>(StorageKind.Primitive);
            slot.Govern(account);
            slot.EnsureGroups(Many);
            (CanonicalArena arena, int node, int[] groups) = Batch(new Random(5), rows);
            long before = GC.GetAllocatedBytesForCurrentThread();
            slot.StepRows(new BatchInput(1, arena, node, groups.Length, default), groups);
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(each, slot.Result(Many - 1));
            slot.Release();
            account.LetGo();
        }

        Assert.InRange(least, 0, Allowed);
    }

    private static void Same<TSketch, TFirst, TResult>(
        Func<SketchSlot<TSketch, TFirst, TResult>> make, Func<List<double>, (TSketch Sketch, TResult Answer)> alone, Func<List<double>, bool> inLine)
        where TSketch : class, IGroupSketch<TSketch>
        where TFirst : unmanaged
    {
        Random random = new Random(29);
        using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(256 << 20));

        // Two lanes, some groups of one, some of the other, some of both; and a third of none, whose groups come later.
        List<double>[][] rows = [Values(random, 6), Values(random, 140)];
        TableArrays[] accounts = [new TableArrays(memory), new TableArrays(memory), new TableArrays(memory)];
        SketchSlot<TSketch, TFirst, TResult>[] lanes = new SketchSlot<TSketch, TFirst, TResult>[2];
        for (int lane = 0; lane < lanes.Length; lane++)
        {
            lanes[lane] = make();
            lanes[lane].Govern(accounts[lane]);
            lanes[lane].EnsureGroups(Groups);
            Step(lanes[lane], random, rows[lane]);
            Check(lanes[lane], rows[lane], alone, inLine);
        }

        // Written to the scratch and read back, the groups in another order.
        int[] every = [.. Enumerable.Range(0, Groups)];
        int[] turned = [.. every.Reverse()];
        SpillBuffer buffer = SpillBuffer.Growing(memory);
        lanes[1].WriteStates(turned, buffer);
        SketchSlot<TSketch, TFirst, TResult> read = make();
        read.Govern(accounts[2]);
        SpillReader reader = new SpillReader(buffer.Written.Span);
        read.ReadStates(ref reader, Groups);
        buffer.Release();
        Check(read, [.. turned.Select(g => rows[1][g])], alone, inLine);

        // One lane's merged into the other's, then what the scratch gave back moved there.
        lanes[0].MergeFrom(lanes[1], every, every);
        List<double>[] both = [.. every.Select(g => (List<double>)[.. rows[0][g], .. rows[1][g]])];
        Check(lanes[0], both, alone, inLine);
        lanes[0].MoveFrom(read, every, turned);
        List<double>[] all = [.. every.Select(g => (List<double>)[.. both[g], .. rows[1][g]])];
        Check(lanes[0], all, alone, inLine);

        // A stream keeps the groups it has not closed, and others come after them.
        int[] kept = [.. every.Where(static g => g % 3 != 0)];
        lanes[0].Keep(kept);
        lanes[0].EnsureGroups(Groups);
        Check(lanes[0], [.. every.Select(g => g < kept.Length ? all[kept[g]] : [])], alone, inLine);

        foreach (SketchSlot<TSketch, TFirst, TResult> slot in lanes.Append(read))
        {
            slot.Release();
            Assert.Equal(0, slot.Footprint);
        }

        Array.ForEach(accounts, static account => account.LetGo());
        Assert.Equal(0, memory.Measured);
        Assert.Equal(0, memory.Held);
    }

    private static void Check<TSketch, TFirst, TResult>(
        SketchSlot<TSketch, TFirst, TResult> slot, List<double>[] rows, Func<List<double>, (TSketch Sketch, TResult Answer)> alone, Func<List<double>, bool> inLine)
        where TSketch : class, IGroupSketch<TSketch>
        where TFirst : unmanaged
    {
        int[] every = [.. Enumerable.Range(0, Groups)];
        TResult[] answers = new TResult[Groups];
        slot.Results(every, answers);
        byte[]?[] states = new byte[Groups][];
        slot.ExportStates(every, new StateExport { Sketches = states });
        ArrayBufferWriter<byte> encoded = new ArrayBufferWriter<byte>();
        for (int group = 0; group < Groups; group++)
        {
            (TSketch sketch, TResult answer) = alone(rows[group]);
            Assert.Equal(answer, answers[group]);
            Assert.Equal(answer, slot.Result(group));
            encoded.ResetWrittenCount();
            sketch.Encode(encoded);
            Assert.Equal(encoded.WrittenSpan.ToArray(), states[group]);
            if (inLine(rows[group]))
            {
                Assert.Null(slot.Held(group));
            }
        }
    }

    /// <summary>The values of each group, <paramref name="most"/> at most, of both signs, zeros and NaNs among them, some met again.</summary>
    private static List<double>[] Values(Random random, int most)
    {
        List<double>[] values = new List<double>[Groups];
        for (int group = 0; group < values.Length; group++)
        {
            values[group] = [];
            for (int i = random.Next(most + 1); i > 0; i--)
            {
                values[group].Add(random.Next(12) switch
                {
                    0 => 0,
                    1 => -0.0,
                    2 when most > 6 => double.NaN,
                    3 or 4 when values[group].Count > 0 => values[group][0],
                    _ => (random.NextDouble() * 2_000) - 500,
                });
            }
        }

        return values;
    }

    /// <summary>Every group's values stepped into <paramref name="slot"/>, the rows of all of them shuffled.</summary>
    private static void Step(AggregateSlot slot, Random random, List<double>[] values)
    {
        (CanonicalArena arena, int node, int[] groups) = Batch(random, values);
        slot.StepRows(new BatchInput(1, arena, node, groups.Length, default), groups);
    }

    /// <summary>A batch of every group's values, shuffled, and each row's group.</summary>
    private static (CanonicalArena Arena, int Node, int[] Groups) Batch(Random random, List<double>[] values)
    {
        (int Group, double Value)[] rows = [.. values.SelectMany(static (list, group) => list.Select(value => (group, value)))];
        random.Shuffle(rows);
        CanonicalArena arena = new CanonicalArena();
        DType dtype = new DTypeArena().Primitive(PType.F64, Nullability.NonNullable);
        VortexBuffer buffer = arena.Allocate(rows.Length * sizeof(double), 8, out Span<byte> into);
        MemoryMarshal.AsBytes<double>(rows.Select(static r => r.Value).ToArray()).CopyTo(into);
        int node = arena.AddPrimitive(dtype, rows.Length, Validity.NonNullable, PType.F64, buffer);
        return (arena, node, [.. rows.Select(static r => r.Group)]);
    }

    private static double Allocated(Func<object> make)
    {
        object[] held = new object[1_000];
        held[0] = make();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < held.Length; i++)
        {
            held[i] = make();
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(held);
        return (double)allocated / held.Length;
    }
}
