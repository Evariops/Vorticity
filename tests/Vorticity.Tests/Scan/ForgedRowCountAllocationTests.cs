// What a filtered read of a file whose row count is forged allocates, on every thread: the encoding's answer took a bitmap
// and a state a row of the count declared, which a file of a few kilobytes set at a billion and a half, past the ceiling
// that holds the decode of the same rows.
using System;
using System.Threading.Tasks;
using Vorticity.File;
using Xunit;

namespace Vorticity.Tests.Scan;

[Collection(nameof(AllocationCollection))]
[Trait("Category", "RunsAlone")]
public sealed class ForgedRowCountAllocationTests
{
    /// <summary>Far under the ceiling of 256 MiB the rows would pass, and far over what the refusal takes.</summary>
    private const long MostAllocated = 64L << 20;

    [Theory]
    [InlineData("dictionary")]
    [InlineData("sparse")]
    public async Task AFilteredReadOfAForgedCountAllocatesWithinTheCeiling(string shape)
    {
        byte[] bytes = ForgedRowCountTests.Forged(
            await ForgedRowCountTests.WriteAsync(shape == "dictionary" ? i => ((i * 7919L) % 7) * 1_000_003L : i => i % 4001 == 0 ? 3 : 0),
            1_500_000_000L);
        GC.Collect();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await Assert.ThrowsAsync<VortexFormatException>(() => ForgedRowCountTests.ReadAsync(bytes, VortexOpenOptions.Default, filtered: true));
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.True(allocated < MostAllocated, $"{allocated >> 20} MiB allocated by a filtered read of a file of {bytes.Length} bytes.");
    }
}
