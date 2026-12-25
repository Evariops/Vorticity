// A short, deterministic fuzz campaign over the region of a list's paths, and the forged regions a checksum lets through.
//
// The region's checksum proves its bytes are those a writer wrote, not that the writer was this library: an object a third
// party wrote reaches the parser whole. Every count it declares is held to the bytes left before anything is allocated by
// it, so a region of a few bytes cannot ask for gigabytes, and whatever does not read throws VortexFormatException.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Indexes;
using Vorticity.Types;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Indexes;

public sealed partial class PathCountsFuzzTests
{
    /// <summary>The bytes a parse may allocate for each byte of its region, besides the 64 KiB an exception and its trace may take.</summary>
    private const long BytesPerByte = 64;

    /// <summary>A region the writer built reads back: its emitters, each whole, and every tree.</summary>
    [Fact]
    public async Task AWrittenRegionReadsBack()
    {
        byte[] region = await RegionAsync();
        PathCounts counts = PathCounts.From(region);
        Assert.Equal(2, counts.Emitters);
        for (int emitter = 0; emitter < counts.Emitters; emitter++)
        {
            Assert.True(counts.IsComplete(emitter));
            Assert.True(counts.TreeOf(emitter).Count > 1);
        }
    }

    /// <summary>
    /// The invariant: a region whose bytes were changed, cut or stretched reads, every tree of it, or throws
    /// <see cref="VortexFormatException"/>; and whatever it does, it allocates in proportion to its bytes.
    /// </summary>
    [Fact]
    public async Task MutatedRegionsReadOrRefuseCleanly()
    {
        byte[] written = await RegionAsync();
        Random random = new Random(20261213);
        int read = 0;
        for (int i = 0; i < 4_000; i++)
        {
            byte[] bytes = Mutate(written, random);
            long before = GC.GetAllocatedBytesForCurrentThread();
            read += Refusals.ReadOrRefused<VortexFormatException>(() => ReadWhole(bytes)) ? 1 : 0;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated <= (BytesPerByte * bytes.Length) + (64 << 10), $"iteration {i}: {allocated} bytes allocated for a region of {bytes.Length}");
        }

        // Without it, a campaign that refuses every mutation at the version proves nothing of the counts; and one that
        // refuses none, nothing of the refusals.
        Assert.True(read > 100, $"only {read} of 4 000 mutations read");
        Assert.True(read < 3_900, $"{read} of 4 000 mutations read: the mutations change nothing that matters");
    }

    /// <summary>
    /// Regions of a few bytes that declare a count past what they hold, each a varint of 2^31 - 1: of fields, elements,
    /// emitters, a key's bytes, a tree's nodes. Each is refused, before anything of that size is allocated.
    /// </summary>
    [Theory]
    [InlineData("fields")]
    [InlineData("elements")]
    [InlineData("element bytes")]
    [InlineData("emitters")]
    [InlineData("key bytes")]
    [InlineData("nodes")]
    [InlineData("rows")]
    public void ACountPastItsBytesIsRefusedBeforeItIsAllocated(string forged)
    {
        const ulong Most = int.MaxValue;
        List<byte> region = [PathCounts.Version];
        PathCounts.WriteCount(region, forged == "fields" ? Most : 1);
        PathCounts.WriteCount(region, 0);
        PathCounts.WriteCount(region, 1);
        PathCounts.WriteCount(region, 1);
        PathCounts.WriteCount(region, 1);
        PathCounts.WriteCount(region, 0);
        region.Add(1);
        region.AddRange(BitConverter.GetBytes(0.0));
        PathCounts.WriteCount(region, forged == "elements" ? Most : 1);
        PathCounts.WriteCount(region, forged == "element bytes" ? Most : 1);
        region.Add(7);
        PathCounts.WriteCount(region, forged == "emitters" ? Most : 1);
        PathCounts.WriteCount(region, forged == "key bytes" ? Most : 1);
        region.Add(9);
        region.Add(1);
        PathCounts.WriteCount(region, forged == "nodes" ? Most : 1);
        PathCounts.WriteCount(region, 6);
        PathCounts.WriteCount(region, 0);
        PathCounts.WriteCount(region, 0);
        PathCounts.WriteCount(region, forged == "rows" ? ulong.MaxValue : 1);
        WriteSum(region, 5);
        PathCounts.WriteCount(region, 0);
        WriteSum(region, 0);
        byte[] bytes = [.. region];

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<VortexFormatException>(() => ReadWhole(bytes));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated <= 64 << 10, $"{allocated} bytes allocated for a region of {bytes.Length}");
    }

    /// <summary>The forged region of the theory above with no count forged reads: what the theory refuses is the count alone.</summary>
    [Fact]
    public void TheForgedRegionReadsWhenNothingIsForged()
    {
        List<byte> region = [PathCounts.Version];
        foreach (ulong count in (ulong[])[1, 0, 1, 1, 1, 0])
        {
            PathCounts.WriteCount(region, count);
        }

        region.Add(1);
        region.AddRange(BitConverter.GetBytes(0.0));
        PathCounts.WriteCount(region, 1);
        PathCounts.WriteCount(region, 1);
        region.Add(7);
        PathCounts.WriteCount(region, 1);
        PathCounts.WriteCount(region, 1);
        region.Add(9);
        region.Add(1);
        PathCounts.WriteCount(region, 1);
        PathCounts.WriteCount(region, 6);
        PathCounts.WriteCount(region, 0);
        PathCounts.WriteCount(region, 0);
        PathCounts.WriteCount(region, 1);
        WriteSum(region, 5);
        PathCounts.WriteCount(region, 0);
        WriteSum(region, 0);

        PathCounts counts = PathCounts.From([.. region]);
        PathTree tree = counts.TreeOf(0);
        Assert.Equal((1, 1L), (tree.Count, tree.EndingRows[0]));
        Assert.Equal((Int128)5, tree.EndingSums[0]);
    }

    /// <summary>
    /// An emitter is found by a search of the keys in their order, so a region whose keys are not in strictly increasing
    /// order would lose an emitter, its rows answered as none: it is refused instead. In order, each is found.
    /// </summary>
    [Theory]
    [InlineData(new byte[] { 4, 9 }, true)]
    [InlineData(new byte[] { 2, 4, 9 }, true)]
    [InlineData(new byte[] { 9, 4 }, false)]
    [InlineData(new byte[] { 2, 9, 4 }, false)]
    [InlineData(new byte[] { 4, 4 }, false)]
    public void ARegionWhoseEmittersAreOutOfOrderIsRefused(byte[] keys, bool ordered)
    {
        byte[] region = RegionOf(keys);
        if (!ordered)
        {
            Assert.Throws<VortexFormatException>(() => PathCounts.From(region));
            return;
        }

        PathCounts counts = PathCounts.From(region);
        for (int e = 0; e < keys.Length; e++)
        {
            Assert.Equal(e, counts.Find([keys[e]]));
        }

        Assert.Equal(-1, counts.Find([5]));
    }

    /// <summary>The region of <see cref="TheForgedRegionReadsWhenNothingIsForged"/>, with an emitter of one node for each key of one byte.</summary>
    private static byte[] RegionOf(byte[] keys)
    {
        List<byte> region = [PathCounts.Version];
        foreach (ulong count in (ulong[])[1, 0, 1, 1, 1, 0])
        {
            PathCounts.WriteCount(region, count);
        }

        region.Add(1);
        region.AddRange(BitConverter.GetBytes(0.0));
        PathCounts.WriteCount(region, 1);
        PathCounts.WriteCount(region, 1);
        region.Add(7);
        PathCounts.WriteCount(region, (ulong)keys.Length);
        foreach (byte key in keys)
        {
            PathCounts.WriteCount(region, 1);
            region.Add(key);
            region.Add(1);
            PathCounts.WriteCount(region, 1);
            PathCounts.WriteCount(region, 6);
        }

        foreach (byte key in keys)
        {
            PathCounts.WriteCount(region, 0);
            PathCounts.WriteCount(region, 0);
            PathCounts.WriteCount(region, 1);
            WriteSum(region, key);
            PathCounts.WriteCount(region, 0);
            WriteSum(region, 0);
        }

        return [.. region];
    }

    /// <summary>Reads the region and every tree of it, and every key and element, as a question does.</summary>
    private static void ReadWhole(byte[] bytes)
    {
        PathCounts counts = PathCounts.From(bytes);
        for (int emitter = 0; emitter < counts.Emitters; emitter++)
        {
            _ = counts.KeyOf(emitter);
            PathTree tree = counts.TreeOf(emitter);
            for (int node = 1; node < tree.Count; node++)
            {
                _ = counts.Element(tree.Element[node]);
            }
        }
    }

    /// <summary>A byte changed, a varint's place given an extreme value, the region cut, or bytes put in or taken out.</summary>
    private static byte[] Mutate(byte[] written, Random random)
    {
        byte[] bytes = (byte[])written.Clone();
        switch (random.Next(5))
        {
            case 0:
                bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                return bytes;
            case 1:
                // A varint of 2^31 - 1 or 2^63 - 1 over five or nine bytes: a count or a length past anything held.
                int at = random.Next(bytes.Length);
                byte[] extreme = random.Next(2) == 0 ? [0xFF, 0xFF, 0xFF, 0xFF, 0x07] : [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F];
                extreme.AsSpan(0, Math.Min(extreme.Length, bytes.Length - at)).CopyTo(bytes.AsSpan(at));
                return bytes;
            case 2:
                return bytes[..random.Next(bytes.Length)];
            case 3:
                int put = random.Next(bytes.Length);
                return [.. bytes[..put], (byte)random.Next(256), .. bytes[put..]];
            default:
                int taken = random.Next(bytes.Length);
                return [.. bytes[..taken], .. bytes[(taken + 1)..]];
        }
    }

    /// <summary>The region a builder writes of two services' stacks, with a measure, over a batch of rows read back from a file.</summary>
    private static async Task<byte[]> RegionAsync()
    {
        Row[] rows = new Row[600];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new Row(i % 2 == 0 ? "api" : "db", i % 5 == 0 ? ["main"] : ["main", $"run{i % 3}", $"f{i % 7}"], i - 300);
        }

        using MemoryStream stream = new MemoryStream();
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)), Row.Schema))
        {
            await writer.WriteAsync<Row>(rows, TestContext.Current.CancellationToken);
            await writer.CompleteAsync(TestContext.Current.CancellationToken);
        }

        await using VortexFile file = await MemoryFiles.OpenAsync(stream.ToArray());
        PathCountsPlan plan = new PathCountsPlan([nameof(Row.Service)], [nameof(Row.Stack)], ListEnd.Last, [nameof(Row.Value)], 1 << 14);
        PathCountsBuilder builder = PathCountsBuilder.For(plan, VortexTypes.ToDType(Row.Schema, new DTypeArena()), TestAccount.Shared)!;
        await foreach (RecordBatch read in file.Scan<Row>().ToBatchesAsync(TestContext.Current.CancellationToken))
        {
            using RecordBatch batch = read;
            CanonicalNode root = batch.Arena.GetNode(batch.RootIndex);
            builder.Feed(batch.Arena, [root.GetFieldIndex(0), root.GetFieldIndex(1), root.GetFieldIndex(2)], batch.RowCount);
        }

        return builder.Finish() ?? throw new InvalidOperationException("The builder wrote no region.");
    }

    [VortexRecord]
    public partial record struct Row(string Service, string[] Stack, long Value);

    private static void WriteSum(List<byte> into, Int128 value)
    {
        Span<byte> bytes = stackalloc byte[PathCounts.MaxSumLength];
        into.AddRange(bytes[..PathCounts.WriteSum(bytes, value)]);
    }
}
