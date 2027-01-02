using Vorticity.Buffers;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Writing;

/// <summary>Whom the entries of a file's counts are counted for: a share of the writer's memory, every column's together.</summary>
public sealed class CountsAccountTests
{
    [Fact]
    public void EntriesTakeTheirShareOfTheMemoryAndNoMore()
    {
        Limited memory = new Limited(64);
        CountsAccount entries = new CountsAccount(memory);
        Assert.Equal(16, entries.Limit);
        Assert.True(entries.TryTake(10));
        Assert.False(entries.TryTake(7));
        Assert.Equal(10, memory.Taken);
        Assert.True(entries.TryTake(6));
        Assert.Equal((16, 16), (entries.Held, memory.Taken));

        // What one column gives back serves another, and the share follows the memory as it is now.
        entries.Give(10);
        Assert.True(entries.TryTake(9));
        memory.Most = 32;
        entries.Give(9);
        Assert.False(entries.TryTake(3));
        Assert.True(entries.TryTake(2));
        Assert.Equal((8, 8), (entries.Held, memory.Taken));
    }

    [Fact]
    public void EntriesTakeOnlyWhatIsFree()
    {
        Limited memory = new Limited(64) { Free = 3 };
        CountsAccount entries = new CountsAccount(memory);
        Assert.False(entries.TryTake(4));
        Assert.Equal((0, 0), (entries.Held, memory.Taken));
        Assert.True(entries.TryTake(3));
    }

    private sealed class Limited(long most) : MemoryAccount
    {
        internal long Most { get; set; } = most;

        internal long Taken { get; private set; }

        internal long Free { get; init; } = long.MaxValue;

        internal override long Limit => Most;

        internal override bool TryTake(long bytes)
        {
            Taken += bytes;
            return true;
        }

        internal override bool HasFree(long bytes) => bytes <= Free;

        internal override void Give(long bytes) => Taken -= bytes;

        internal override VortexMemoryException Refused(long bytes) => new VortexMemoryException("Refused.");
    }
}
