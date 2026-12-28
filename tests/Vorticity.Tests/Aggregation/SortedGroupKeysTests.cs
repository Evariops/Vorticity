using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The groups of a sorted column's values, which no index holds while the values come ascending: the same numbers as the
/// keys that hash give every row, whatever breaks the order: a range read after a later one, nulls, a selection, a NaN,
/// groups dropped between two batches, another lane's groups merged in.
/// </summary>
public sealed class SortedGroupKeysTests
{
    private const int BatchRows = 3_000;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ASortedColumnsRowsTakeTheGroupsAHashGivesThem(int seed)
    {
        Same(seed, VortexType.Int64, static at => (at * 3L) - 40_000);
        Same(seed, VortexType.UInt64, static at => ulong.MaxValue - 1_000_000 + (ulong)at);
        Same(seed, VortexType.Int32, static at => (int)at - 5_000);
        Same(seed, VortexType.Int16, static at => (short)Math.Min(at - 30_000, short.MaxValue));
        Same(seed, VortexType.UInt8, static at => (byte)Math.Min(at / 200, byte.MaxValue));

        // A float's NaN comes before every other value or after them, and its two zeros are one key.
        Same(seed, VortexType.Float64, static at => at < 3 ? double.NaN : at == 5_000 ? -0.0 : at == 5_001 ? 0.0 : (at - 5_000) / 8.0);
        Same(seed, VortexType.Float32, static at => at > 9_000 ? float.NaN : (at - 5_000) / 8f);
        Same(seed, VortexType.Decimal(28, 2), static at => (Int128)at << 70);
    }

    [Fact]
    public void KeysThatAscendTakeNoIndex()
    {
        // One of the values each batch starts at was the last of the batch before: the one group two batches share.
        FixedKeys<long> keys = new FixedKeys<long>(Shape(VortexType.Int64), sorted: true);
        long[] values = new long[BatchRows];
        Block<int> groups = Blocks.Allocate<int>(BatchRows);
        for (int batch = 0; batch < 30; batch++)
        {
            for (int row = 0; row < BatchRows; row++)
            {
                values[row] = ((long)batch * (BatchRows - 1)) + row;
            }

            Assert.False(keys.AssignValues(values, [], BatchRows, [], groups, new GroupRanges()));
            Assert.Equal(values, groups.AsSpan(0, BatchRows).ToArray().Select(static group => (long)group));
        }

        // The keys alone, in an array that doubled.
        Assert.Equal((30 * (BatchRows - 1)) + 1, keys.Count);
        Assert.InRange(keys.Footprint, keys.Count * sizeof(long), 2L * keys.Count * sizeof(long));

        // Long runs go by range, as before.
        values.AsSpan().Fill(1_000_000);
        GroupRanges ranges = new GroupRanges();
        Assert.True(keys.AssignValues(values, [], BatchRows, [], groups, ranges));
        Assert.Equal(1, ranges.Count);
        Assert.Equal(keys.Count - 1, ranges.GroupAt(0));
    }

    [Fact]
    public void AValueMetTwiceMakesOneGroupWhereverTheRowsRepeatIt()
    {
        // One repeat in rows that all ascend otherwise, in a vector of them or past the last whole one.
        const int rows = 39;
        Block<int> groups = Blocks.Allocate<int>(rows);
        for (int repeat = 1; repeat < rows; repeat++)
        {
            FixedKeys<long> keys = new FixedKeys<long>(Shape(VortexType.Int64), sorted: true);
            int[] expected = [.. Enumerable.Range(0, rows).Select(row => row < repeat ? row : row - 1)];
            Assert.False(keys.AssignValues([.. expected.Select(static at => at + 5L)], [], rows, [], groups, new GroupRanges()));
            Assert.Equal(expected, groups.AsSpan(0, rows).ToArray());
            Assert.Equal(rows - 1, keys.Count);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheNullAmongTheGroupsKeptIsNoKey(bool first)
    {
        // The null's place among the keys holds a zero, greater than every key before it or less than every one after.
        FixedKeys<int> keys = new FixedKeys<int>(Shape(VortexType.Int32), sorted: true);
        int least = first ? 1 : -20;
        int nullGroup = first ? 0 : 20;
        Assert.Equal(0, first ? keys.NullGroup() : keys.Lookup(least));
        for (int value = least; value < least + 20; value++)
        {
            Assert.Equal(value - least + (first ? 1 : 0), keys.Lookup(value));
        }

        Assert.Equal(nullGroup, keys.NullGroup());
        keys.Keep([.. Enumerable.Range(0, 21)]);
        Assert.Equal(nullGroup, keys.NullNumber);
        Assert.Equal(21, keys.Lookup(0));
        Assert.Equal(nullGroup, keys.NullGroup());
        Assert.Equal(22, keys.Lookup(100));
        Assert.Equal(21, keys.Lookup(0));
    }

    [Fact]
    public void ValuesOutOfOrderAreFoundOnceEachWhereverTheyLie()
    {
        // Ranges in no order: the first after the last, their values apart from the run past a few, then all in the index.
        FixedKeys<int> keys = new FixedKeys<int>(Shape(VortexType.Int32), sorted: true);
        Dictionary<int, int> expected = [];
        foreach ((int from, int count) in new[] { (50_000, 5_000), (10, 40), (54_990, 30), (0, 60), (20_000, 5_000), (0, 200), (49_000, 8_000) })
        {
            for (int value = from; value < from + count; value++)
            {
                expected.TryAdd(value, expected.Count);
                Assert.Equal(expected[value], keys.Lookup(value));
            }
        }

        Assert.Equal(expected.Count, keys.Count);
    }

    /// <summary>
    /// The same batches given to the keys of a sorted column and to keys that hash: runs of one row to a few hundred, some
    /// batches from further back, some with nulls, some with a selection, groups dropped after some, and now and then the
    /// groups merged into the keys of another lane.
    /// </summary>
    private static void Same<T>(int seed, VortexType type, Func<long, T> value)
        where T : unmanaged, IEquatable<T>, IComparable<T>
    {
        Random random = new Random(seed);
        FixedKeys<T> sorted = new FixedKeys<T>(Shape(type), sorted: true);
        FixedKeys<T> hashed = new FixedKeys<T>(Shape(type), sorted: false, probeAhead: -1);
        FixedKeys<T> sortedInto = new FixedKeys<T>(Shape(type), sorted: true);
        FixedKeys<T> hashedInto = new FixedKeys<T>(Shape(type), sorted: false, probeAhead: -1);
        T[] values = new T[BatchRows];
        ulong[] validity = new ulong[(BatchRows + 63) >> 6];
        ulong[] selection = new ulong[validity.Length];
        Block<int> sortedGroups = Blocks.Allocate<int>(BatchRows);
        Block<int> hashedGroups = Blocks.Allocate<int>(BatchRows);
        long at = 0;
        for (int batch = 0; batch < 60; batch++)
        {
            string where = $"{typeof(T).Name}, seed {seed}, batch {batch}";
            at = random.Next(9) == 0 ? random.NextInt64(at + 1) : at;
            int run = random.Next(3) switch { 0 => 1, 1 => 3, _ => 300 };
            int rows = random.Next(1, BatchRows + 1);
            for (int row = 0; row < rows; row++)
            {
                at += random.Next(run) == 0 ? random.Next(1, 4) : 0;
                values[row] = value(at);
            }

            bool nulls = random.Next(4) == 0;
            bool selected = random.Next(4) == 0;
            for (int word = 0; word < validity.Length; word++)
            {
                validity[word] = random.Next(3) == 0 ? 0 : ulong.MaxValue;
                selection[word] = (ulong)random.NextInt64();
            }

            Assign(sorted, sortedGroups);
            Assign(hashed, hashedGroups);
            for (int row = 0; row < rows; row++)
            {
                if (!selected || ((selection[row >> 6] >> (row & 63)) & 1) != 0)
                {
                    Assert.True(sortedGroups[row] == hashedGroups[row], $"{where}, row {row}: group {sortedGroups[row]} for {hashedGroups[row]}");
                }
            }

            Agree(sorted, hashed, where);
            if (random.Next(4) == 0)
            {
                // The last groups, or one in three, or none.
                int step = random.Next(3) switch { 0 => 1, 1 => 3, _ => int.MaxValue };
                int first = step == 1 ? sorted.Count - (sorted.Count / 3) : 0;
                int[] kept = [.. Enumerable.Range(first, sorted.Count - first).Where(group => step != int.MaxValue && group % step == 0)];
                bool carry = random.Next(2) == 0;
                Keep(sorted, kept, carry);
                Keep(hashed, kept, carry);
                Agree(sorted, hashed, where);
            }

            if (random.Next(6) == 0)
            {
                int[] all = [.. Enumerable.Range(0, sorted.Count)];
                int[] sortedMap = new int[all.Length];
                int[] hashedMap = new int[all.Length];
                sorted.MergeInto(sortedInto, all, sortedMap);
                hashed.MergeInto(hashedInto, all, hashedMap);
                Assert.Equal(hashedMap, sortedMap);
                Agree(sortedInto, hashedInto, where);
            }

            void Assign(FixedKeys<T> keys, Block<int> groups)
            {
                GroupRanges ranges = new GroupRanges();
                if (keys.AssignValues(values.AsSpan(0, rows), nulls ? validity : [], rows, selected ? selection : [], groups, ranges))
                {
                    for (int r = 0; r < ranges.Count; r++)
                    {
                        groups.AsSpan(ranges.StartAt(r), ranges.EndAt(r) - ranges.StartAt(r)).Fill(ranges.GroupAt(r));
                    }
                }
            }
        }

        // Let go, the keys start again as new ones.
        sorted.Release();
        hashed.Release();
        for (int row = 0; row < 500; row++)
        {
            Assert.Equal(hashed.Lookup(value(row / 2)), sorted.Lookup(value(row / 2)));
        }
    }

    private static void Keep<T>(FixedKeys<T> keys, int[] groups, bool carry)
        where T : unmanaged, IEquatable<T>, IComparable<T>
    {
        if (carry)
        {
            keys.Carry(groups);
        }
        else
        {
            keys.Keep(groups);
        }
    }

    private static void Agree<T>(FixedKeys<T> sorted, FixedKeys<T> hashed, string where)
        where T : unmanaged, IEquatable<T>, IComparable<T>
    {
        Assert.True(hashed.Count == sorted.Count && hashed.NullNumber == sorted.NullNumber, where);
        for (int group = 0; group < sorted.Count; group++)
        {
            Assert.True(group == sorted.NullNumber || sorted.KeyAt(group).Equals(hashed.KeyAt(group)), $"{where}, group {group}");
        }
    }

    private static ColumnShape Shape(VortexType type) =>
        new ColumnShape(new ColumnSym(Expr.Field("k"), type, null, null, -1, []));
}
