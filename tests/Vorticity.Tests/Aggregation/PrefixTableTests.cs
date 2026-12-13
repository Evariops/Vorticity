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
