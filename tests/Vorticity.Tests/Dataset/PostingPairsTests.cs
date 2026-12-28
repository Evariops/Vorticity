// The sort of the pairs an object's hashed postings leave: against the runtime's own, over the shapes hashes take.
using System;
using System.Linq;
using Vorticity.Dataset;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class PostingPairsTests
{
    /// <summary>
    /// Pairs of hashes of every kind, spread, sharing their first bytes, of a few values or of one, in no order, in order and in
    /// the opposite one, come out as a comparison sort puts them: by hash, then by block.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(47)]
    [InlineData(300)]
    [InlineData(70_000)]
    public void PairsAreSortedByHashThenByBlock(int count)
    {
        Random random = new Random(count);
        Func<int, ulong>[] kinds =
        [
            _ => (ulong)random.NextInt64(long.MinValue, long.MaxValue),
            _ => (ulong)random.Next(256),
            _ => 0xABCD_EF01_0000_0000 | (uint)random.Next(),
            _ => (ulong)random.Next(3) << 60,
            static _ => ulong.MaxValue,
            static i => (ulong)i << 32,
            static i => ulong.MaxValue - ((ulong)i << 40),
        ];
        foreach (Func<int, ulong> hash in kinds)
        {
            PartitionPostings.Pair[] pairs = [.. Enumerable.Range(0, count).Select(i => new PartitionPostings.Pair(hash(i), (uint)random.Next(count)))];
            (ulong, uint)[] expected = [.. pairs.Select(static p => (p.Hash, p.Block)).Order()];
            PartitionPostings.Pair.Sort(pairs);
            Assert.Equal(expected, pairs.Select(static p => (p.Hash, p.Block)));
        }
    }
}
