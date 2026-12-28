// A question's admission (AggregationEngine.AdmitAsync): one whose budget has no room for its first lane's working memory
// waits in the budget's line, behind the work that waits already, and starts once the work that goes on gives it back; it
// goes past the ceiling, rather than fail, once nothing goes on that would.
using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed class AdmissionWaitTests
{
    private const long Mib = 1L << 20;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A budget of its own ceiling under the process's, as a host's is.</summary>
    private static QueryMemoryBudget Budget(long ceiling) => new QueryMemoryBudget(ceiling, QueryMemoryBudget.Process);

    [Theory]
    [InlineData(0)]
    [InlineData(4096)]
    public async Task AQuestionWaitsForTheRoomAnotherGivesBackWhateverItHolds(long held)
    {
        QueryMemoryBudget budget = Budget(3 * Mib / 2);
        QueryMemory holder = new QueryMemory(budget);
        Assert.True(holder.TryGrow(Mib));
        using QueryMemory.Doing running = holder.Runs();
        using QueryMemory waiting = new QueryMemory(budget);
        Assert.True(waiting.TryGrow(held));

        Task<int> admitted = AggregationEngine.AdmitAsync(waiting, 4, 0, Ct).AsTask();
        Assert.False(admitted.IsCompleted);
        Assert.Equal(held, waiting.Held);
        holder.Dispose();

        Assert.Equal(1, await admitted.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.InRange(waiting.Held, held + 1, held + Mib);
        Assert.Equal(waiting.Held, waiting.Measured + held);
        Assert.Equal(waiting.Held, budget.ReservedBytes);
        waiting.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task AQuestionStartsPastTheCeilingOnceNothingGoesOnThatWouldMakeTheRoom()
    {
        QueryMemoryBudget budget = Budget(3 * Mib / 2);
        using QueryMemory holder = new QueryMemory(budget);
        Assert.True(holder.TryGrow(Mib));
        using QueryMemory waiting = new QueryMemory(budget);
        Task<int> admitted;
        using (holder.Runs())
        {
            admitted = AggregationEngine.AdmitAsync(waiting, 1, 0, Ct).AsTask();
            Assert.False(admitted.IsCompleted);
        }

        // The holder keeps its memory and goes on no more: its reader has a batch in hand.
        Assert.Equal(1, await admitted.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(waiting.Held > 0);
        Assert.Equal(waiting.Held + holder.Held, budget.ReservedBytes);
    }

    [Fact]
    public async Task ALaneNoBudgetCouldGrantStartsAtOnce()
    {
        QueryMemoryBudget budget = Budget(Mib / 2);
        QueryMemory memory = new QueryMemory(budget);
        ValueTask<int> admitting = AggregationEngine.AdmitAsync(memory, 1, 0, Ct);
        Assert.True(admitting.IsCompleted);
        Assert.Equal(1, await admitting);
        Assert.Equal(memory.Held, memory.Measured);
        memory.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task AQuestionAdmittedAtOnceWaitsForNothing()
    {
        QueryMemoryBudget budget = Budget(64 * Mib);
        using QueryMemory memory = new QueryMemory(budget);
        ValueTask<int> admitting = AggregationEngine.AdmitAsync(memory, 4, 0, Ct);
        Assert.True(admitting.IsCompletedSuccessfully);
        Assert.Equal(4, await admitting);
        Assert.Equal(memory.Held, memory.Measured);
    }
}
