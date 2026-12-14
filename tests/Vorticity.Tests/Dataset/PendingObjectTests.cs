// A streamed object goes through a pipe to the store's put, which the writer fills while the put reads it. The library's
// stores complete the pipe's reader whatever happens, which is what tells the writer that the put stopped; a store of a
// third party may not, and the writer must hear of its failure all the same.
using System;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class PendingObjectTests
{
    /// <summary>
    /// A put that fails without completing what it reads: the writer, past what the pipe holds, hears of the failure rather
    /// than waiting on a pipe nobody empties.
    /// </summary>
    [Fact]
    public async Task AWriteHearsOfAPutThatFailedWithoutCompletingItsContent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using ObjectSegmentSink sink = new ObjectSegmentSink(new LeavesItsContent(inner), "data/left.vortex", streamedFrom: 1 << 10);
        byte[] chunk = new byte[1 << 20];
        Task writes = Task.Run(
            async () =>
            {
                for (int i = 0; i < 16; i++)
                {
                    await sink.WriteAsync(chunk, ct);
                }
            },
            ct);

        Exception thrown = await Assert.ThrowsAnyAsync<Exception>(() => writes.WaitAsync(Eventually.Patience, ct));
        Assert.IsNotType<TimeoutException>(thrown);
        Assert.Contains("refuses", thrown.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A store whose streamed put fails at once, its content neither read nor completed.</summary>
    private sealed class LeavesItsContent(IObjectStore inner) : ForwardingStore(inner)
    {
        public override ValueTask<PutOutcome> PutAsync(string key, PipeReader content, long length, PutCondition condition, CancellationToken cancellationToken) =>
            ValueTask.FromException<PutOutcome>(new ObjectStoreException($"This store refuses '{key}', and leaves its content as it is."));
    }
}
