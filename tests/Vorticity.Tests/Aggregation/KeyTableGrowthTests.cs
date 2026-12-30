using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// When a table of keys doubles: full, whatever its budget; for the length of its chains alone, with room to spare and never
/// past the budget, which it does without.
/// </summary>
public sealed class KeyTableGrowthTests
{
    // Six keys a home, one home in each line of four slots: one key in three lies on a chain, past the one in eight that has
    // a table past three tenths full double.
    private const int KeysAHome = 6;

    [Fact]
    public void ATableDoublesForItsChainsWithRoomToSpareAlone()
    {
        Assert.True(Fill(budget: 64L << 20, out TableArrays roomy) > 1_000_000);
        Assert.False(roomy.Overdrawn);

        // Room for the table and its chains, not for twice as many slots.
        Assert.True(Fill(budget: 1_100L << 10, out TableArrays scarce) < 1_000_000);
        Assert.False(scarce.Overdrawn);
    }

    /// <summary>The bytes a table made for 20,000 keys comes to with 15,000, each found again under its first number.</summary>
    private static long Fill(long budget, out TableArrays account)
    {
        using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(budget, QueryMemoryBudget.Process));
        account = new TableArrays(memory) { Overdraws = true };
        KeyTable<long> table = new KeyTable<long>(account);
        table.Reserve(20_000);
        int slots = KeyTable<long>.PrimeAtLeast((20_000 * 10 / 6) + 1);
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < 15_000; i++)
            {
                Assert.Equal(i, table.GetOrAdd((4 * (i / KeysAHome)) + ((long)slots * (i % KeysAHome)), pass == 0 ? i : -1));
            }
        }

        long bytes = table.Footprint;
        table.Release();
        return bytes;
    }
}
