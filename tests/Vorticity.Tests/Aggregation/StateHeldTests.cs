// Another question may have a lane's table laid out at any moment between two of its steps: whatever the lane does to the table, it
// does within one, or what it changes is changed under who writes it.
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Paging;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class StateHeldTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public Task ATableThatTakesFromOthersWaitsForWhoLaysItOut() => OnATableAsync(
        static table => table.TakeHeldAsync(new HeldTables([], new Packets(table.Work!, Packets.DeeperBits)), packet: 0, Ct),
        static table => Array.Exists(table.Slots, static slot => slot.LeavesOther));

    [Fact]
    public Task ATableThatFoldsNoMoreWaitsForWhoLaysItOut() => OnATableAsync(
        static table => table.FoldsNoMoreAsync(Ct),
        static _ => false);

    /// <summary>Does <paramref name="what"/> to a table another has hold of: nothing <paramref name="isChanged"/> sees before it lets go.</summary>
    private static async Task OnATableAsync(Func<AggregationPartition, ValueTask> what, Func<AggregationPartition, bool> isChanged)
    {
        string scratch = TestScratch.Create("vorticity-held-");
        try
        {
            string path = Path.Combine(scratch, "rows.vortex");
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path))
            {
                await writer.WriteAsync<Row>(Enumerable.Range(0, 1_000).Select(static i => new Row(i % 100, i)).ToArray(), Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            Vorticity.Aggregation byKey = file.Scan<Row>().GroupBy(r => r.Key).Select(g => (g.Key, g.CountDistinct(x => x.Value)));
            AggregationPlan plan = byKey.Plan;
            AggregateSlot?[] settled = new AggregateSlot?[plan.Aggregates.Length];
            (ColumnShape[] columns, int[] inputs) = AggregationEngine.Columns(plan, settled);
            QueryMemoryBudget budget = Budgets.Of(64L << 20);
            using Work work = budget.Engine.Begin(budget.Ceiling);
            using AggregationPartition table = new AggregationPartition(plan, settled, columns, inputs, sorted: false, work: work);
            Workspace space = Assert.Single(work.Spaces);

            // As another question does, which lays the table out.
            Assert.True(space.TryHold());
            Task doing = what(table).AsTask();
            Assert.False(doing.IsCompleted);
            Assert.False(isChanged(table));
            space.EndStep();
            await doing.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }
        finally
        {
            Refusals.DeleteDirectory(scratch);
        }
    }

    [VortexRecord]
    public partial record struct Row(int Key, long Value);

    [VortexRecord]
    public partial record struct Counted(int Key, long Values);
}
