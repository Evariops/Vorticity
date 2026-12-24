using System;
using System.Collections.Generic;
using System.IO.Hashing;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The table of a group by prefixes places a node by its path's hash, which depends on the path alone: paths built to
/// share that hash's low bits still spread over the slots, and a table refuses to grow past what it numbers, by a typed
/// exception rather than an overflow.
/// </summary>
public sealed class PrefixTableTests
{
    /// <summary>The blocks a table is made of: its nodes, their sums, the sums of the rows that end at them, the slots and the bytes.</summary>
    private const int Blocks = 5;

    [Fact]
    public void PathsBuiltToShareTheLowBitsOfTheirHashSpreadTheTable()
    {
        // Children of the root, whose hash is 0, drawn until 200 of them share the low 11 bits of their hash: one run of
        // the probe sequence in the 2 048 slots of a new table, past the 128 a node may land from its own slot.
        List<byte[]> built = [];
        List<ulong> hashes = [];
        byte[] element = new byte[8];
        for (long candidate = 0; built.Count < 200; candidate++)
        {
            BitConverter.TryWriteBytes(element, candidate);
            ulong hash = XxHash3.HashToUInt64(element, 0);
            if ((hash & 2_047) == 0)
            {
                built.Add((byte[])element.Clone());
                hashes.Add(hash);
            }
        }

        PrefixTable table = new PrefixTable(measures: 1, memory: null);
        try
        {
            for (int i = 0; i < built.Count; i++)
            {
                Assert.Equal(-1, table.Find(0, built[i]));
                Assert.Equal(i + 1, table.Child(0, built[i]));
                Assert.Equal(i >= 128, table.Spread);
            }

            // Every node found where it was made, its hash, which orders ties, as it was.
            Assert.Equal(1 + built.Count, table.Count);
            for (int i = 0; i < built.Count; i++)
            {
                Assert.Equal(i + 1, table.Find(0, built[i]));
                Assert.Equal(i + 1, table.Child(0, built[i]));
                Assert.Equal(hashes[i], table.PathHash(i + 1));
            }
        }
        finally
        {
            table.Release();
        }
    }

    [Fact]
    public void PathsOfNoDesignLeaveTheTableAsItIs()
    {
        PrefixTable table = new PrefixTable(measures: 1, memory: null);
        try
        {
            byte[] element = new byte[8];
            for (long path = 0; path < 100_000; path++)
            {
                BitConverter.TryWriteBytes(element, path);
                _ = table.Child((int)(path % 64), element);
            }

            Assert.Equal(100_001, table.Count);
            Assert.False(table.Spread);
        }
        finally
        {
            table.Release();
        }
    }

    [Fact]
    public void ARefusalWhileTheTableGrowsLeavesNothingCountedOnceItIsReleased()
    {
        // The first five takes are the new table's; every one after belongs to a growth, the nodes, their sums, the slots or
        // the bytes, up to a table of 131 072 nodes: seven growths of four, and seven of the bytes.
        int refusals = 0;
        for (int refuseAt = Blocks + 1; refuseAt <= 60; refuseAt++)
        {
            RefusingAccount account = new RefusingAccount(refuseAt);
            PrefixTable table = new PrefixTable(measures: 1, account);
            try
            {
                Grow(table, 100_000);
            }
            catch (VortexMemoryException)
            {
                refusals++;
            }

            table.Release();
            Assert.True(account.Held == 0, $"A refusal at take {refuseAt} left {account.Held} bytes counted once the table was released.");
        }

        Assert.True(refusals >= 7 * 4, $"Only {refusals} takes were refused while the table grew.");
    }

    [Fact]
    public void ATableAGrowthWasRefusedKeepsItsNodesAndGrowsOnceGranted()
    {
        for (int refuseAt = Blocks + 1; refuseAt <= 60; refuseAt++)
        {
            RefusingAccount account = new RefusingAccount(refuseAt);
            PrefixTable table = new PrefixTable(measures: 1, account);
            try
            {
                Exception? refused = Record.Exception(() => Grow(table, 100_000));
                Assert.True(refused is null or VortexMemoryException, $"A refusal at take {refuseAt} came out as {refused}");

                // Whatever was made before the refusal is found where it was made, and the account, which refuses once,
                // lets the table grow on.
                int made = table.Count;
                byte[] element = new byte[8];
                for (int path = 0; path < made - 1; path++)
                {
                    BitConverter.TryWriteBytes(element, (long)path);
                    Assert.Equal(path + 1, table.Find(0, element));
                }

                Assert.Equal(100_001, Grow(table, 100_000));
            }
            finally
            {
                table.Release();
            }

            Assert.Equal(0, account.Held);
        }
    }

    /// <summary>
    /// A growth holds at its peak little more than the table it makes: its arrays grow one at a time, each given back once
    /// its successor holds its nodes. Every successor rented before any is given back would hold the old table and the new
    /// one at once, half as much again as the new one alone, all of it counted to the query's budget.
    /// </summary>
    [Fact]
    public void AGrowthHoldsLittleMoreThanTheTableItMakes()
    {
        RefusingAccount account = new RefusingAccount(int.MaxValue);
        PrefixTable table = new PrefixTable(measures: 1, account);
        try
        {
            // 65 536 paths and the root: the last growth took the table from 65 536 nodes to 131 072.
            Assert.Equal(65_537, Grow(table, 65_536));
            Assert.True(
                account.Peak <= account.Held * 11 / 10,
                $"The growth held {account.Peak:N0} bytes at its peak for a table of {account.Held:N0}.");
        }
        finally
        {
            table.Release();
        }

        Assert.Equal(0, account.Held);
    }

    [Fact]
    public void ARefusalWhileATableIsMadeLeavesNothingCounted()
    {
        for (int refuseAt = 1; refuseAt <= Blocks; refuseAt++)
        {
            RefusingAccount account = new RefusingAccount(refuseAt);
            Assert.Throws<VortexMemoryException>(() => new PrefixTable(measures: 1, account));
            Assert.True(account.Held == 0, $"A refusal at take {refuseAt} left {account.Held} bytes counted by a table never made.");
        }
    }

    /// <summary>
    /// Two tables of one set of paths and more merged hold every path of either once, its rows those of both, whatever the
    /// order each made them in; and a path's hash, known from its elements alone, finds the node its parent's gives.
    /// </summary>
    [Fact]
    public void TablesMergedHoldThePathsOfBothUnderTheHashesTheirElementsGive()
    {
        PrefixTable left = new PrefixTable(measures: 1, memory: null);
        PrefixTable right = new PrefixTable(measures: 1, memory: null);
        try
        {
            Dictionary<(int, int), long> expected = [];
            Fold(left, from: 0, to: 40_000, step: 1);
            Fold(right, from: 60_000, to: 20_000, step: -1);
            left.Merge(right);
            Assert.Equal(1 + 60_000 / 100 + 1 + expected.Count, left.Count);
            byte[] element = new byte[4];
            foreach (((int first, int second), long rows) in expected)
            {
                BitConverter.TryWriteBytes(element, first);
                ulong hash = PrefixTable.HashOf(0, element);
                int parent = left.Find(0, element);
                Assert.Equal(hash, left.PathHash(parent));
                BitConverter.TryWriteBytes(element, second);
                int node = left.Child(parent, PrefixTable.HashOf(hash, element), element);
                Assert.Equal(node, left.Find(parent, element));
                Assert.Equal(rows, left.EndingRows(node));
                Assert.Equal((Int128)(rows * second), left.EndingSums(node)[0]);
                Assert.True(left.Element(node).SequenceEqual(element));
            }

            void Fold(PrefixTable table, int from, int to, int step)
            {
                byte[] bytes = new byte[4];
                for (int path = from; path != to + step; path += step)
                {
                    (int first, int second) = (path / 100, path % 100);
                    BitConverter.TryWriteBytes(bytes, first);
                    int parent = table.Child(0, bytes);
                    BitConverter.TryWriteBytes(bytes, second);
                    table.FoldEnding(table.Child(parent, bytes), [second]);
                    expected[(first, second)] = expected.GetValueOrDefault((first, second)) + 1;
                }
            }
        }
        finally
        {
            left.Release();
            right.Release();
        }
    }

    /// <summary>Makes the children 0 to <paramref name="paths"/> - 1 of the root, those already there found: the table's nodes after.</summary>
    private static int Grow(PrefixTable table, int paths)
    {
        byte[] element = new byte[8];
        for (int path = 0; path < paths; path++)
        {
            BitConverter.TryWriteBytes(element, (long)path);
            _ = table.Child(0, element);
        }

        return table.Count;
    }

    [Fact]
    public void ATableRefusesToGrowPastWhatItNumbers()
    {
        Assert.Equal(PrefixTable.MostNodes, PrefixTable.NodesAfter(PrefixTable.MostNodes / 2));
        VortexUnsupportedException nodes = Assert.Throws<VortexUnsupportedException>(() => PrefixTable.NodesAfter(PrefixTable.MostNodes));
        Assert.Contains("536,870,912", nodes.Message, StringComparison.Ordinal);

        Assert.Equal(2_048, PrefixTable.BytesAfter(1_024, 1_000, 100));
        Assert.Equal(Array.MaxLength, PrefixTable.BytesAfter(Array.MaxLength / 2 + 1, Array.MaxLength / 2, 100));
        Assert.Throws<VortexUnsupportedException>(() => PrefixTable.BytesAfter(Array.MaxLength, Array.MaxLength - 10, 11));
        Assert.Throws<VortexUnsupportedException>(() => PrefixTable.BytesAfter(Array.MaxLength, int.MaxValue - 1, int.MaxValue));
    }
}
