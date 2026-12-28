// How much of a chunk a scan reads, from its range of rows, its take, the blocks its pruning left and the share its filter
// kept: whole, a few of its rows, or the batch in flight alone.
using System;
using System.Linq;
using Vorticity.Arrays;
using Vorticity.Compute;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Arrays;

public sealed class ScanReachTests
{
    private const long Rows = 1_000_000;

    private static readonly RowRange Chunk = new RowRange(100_000, 228_000);

    [Fact]
    public void AScanOfEveryRowReadsItsChunksWhole()
    {
        ScanReach reach = new ScanReach();
        Assert.True(reach.IsWhole);
        reach.Set(new RowRange(0, Rows), null, pruned: false, Rows, alone: false);
        Assert.True(reach.IsWhole);
        Assert.Equal(ChunkShare.Whole, reach.Of(Chunk, new RowRange(100_000, 108_192), null));
    }

    [Fact]
    public void ARangeOfRowsReadsAChunkForTheBatchesItCuts()
    {
        ScanReach reach = new ScanReach();
        reach.Set(new RowRange(120_000, 125_000), null, pruned: false, Rows, alone: false);
        Assert.False(reach.IsWhole);
        Assert.Equal(ChunkShare.Once, reach.Of(Chunk, new RowRange(120_000, 125_000), null));
        Assert.Equal(ChunkShare.Few, reach.Of(Chunk, new RowRange(120_000, 122_000), null));

        reach.Set(new RowRange(120_000, 200_000), null, pruned: false, Rows, alone: false);
        Assert.Equal(ChunkShare.Whole, reach.Of(Chunk, new RowRange(120_000, 128_192), null));

        // A batch that covers its chunk reads it whole, whatever the scan reads.
        Assert.Equal(ChunkShare.Whole, reach.Of(new RowRange(120_000, 125_000), new RowRange(119_000, 126_000), null));
    }

    [Fact]
    public void ATakeIsCountedInTheBlocksItsRowsFallIn()
    {
        ScanReach reach = new ScanReach();
        reach.Set(new RowRange(0, Rows), Take(101_000), pruned: false, Rows, alone: false);
        Assert.Equal(ChunkShare.Once, reach.Of(Chunk, new RowRange(100_000, 108_192), null));

        reach.Set(new RowRange(0, Rows), Take(101_000, 150_000, 150_001), pruned: false, Rows, alone: false);
        Assert.Equal(ChunkShare.Few, reach.Of(Chunk, new RowRange(100_000, 108_192), null));

        // Every thousandth row: few rows, and a block decoded for each.
        reach.Set(new RowRange(0, Rows), Take([.. Enumerable.Range(0, 1_000).Select(i => i * 1_000L)]), pruned: false, Rows, alone: false);
        Assert.Equal(ChunkShare.Whole, reach.Of(Chunk, new RowRange(100_000, 108_192), null));
    }

    [Fact]
    public void TheBlocksPruningLeftAreWhatIsRead()
    {
        BlockMask live = new BlockMask(Rows, 1_000);
        live.KeepOnly(new RowRange(100_000, 101_000));
        ScanReach reach = new ScanReach();
        reach.Set(new RowRange(0, Rows), null, pruned: true, Rows, alone: false);
        Assert.Equal(ChunkShare.Once, reach.Of(Chunk, new RowRange(100_000, 108_192), live));

        BlockMask two = new BlockMask(Rows, 1_000);
        two.KeepOnly(new RowRange(100_000, 116_000));
        Assert.Equal(ChunkShare.Few, reach.Of(Chunk, new RowRange(100_000, 108_192), two));

        BlockMask many = new BlockMask(Rows, 1_000);
        many.KeepOnly(new RowRange(100_000, 117_000));
        Assert.Equal(ChunkShare.Whole, reach.Of(Chunk, new RowRange(100_000, 108_192), many));
    }

    [Fact]
    public void TheShareAFilterKeptAndABatchReadAloneCount()
    {
        ScanReach reach = new ScanReach();
        reach.Set(new RowRange(0, Rows), null, pruned: false, Rows, alone: false);
        reach.KeptPerMille = 20;
        Assert.False(reach.IsWhole);
        Assert.Equal(ChunkShare.Few, reach.Of(Chunk, new RowRange(100_000, 108_192), null));
        reach.KeptPerMille = 500;
        Assert.Equal(ChunkShare.Whole, reach.Of(Chunk, new RowRange(100_000, 108_192), null));

        reach.Set(new RowRange(0, Rows), null, pruned: false, Rows, alone: true);
        Assert.Equal(ChunkShare.Once, reach.Of(Chunk, new RowRange(219_808, 228_000), null));

        reach.Clear();
        Assert.True(reach.IsWhole);
    }

    private static RowSelection Take(params long[] rows) => RowSelection.Create(rows, Rows);
}
