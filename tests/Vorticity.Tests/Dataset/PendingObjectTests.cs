// A streamed object goes through a pipe to the store's put, which the writer fills while the put reads it. The library's
// stores complete the pipe's reader whatever happens, which is what tells the writer that the put stopped; a store of a
// third party may not, and the writer must hear all the same that the put ended, failed or not.
using System;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Vorticity.Paging;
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

    /// <summary>
    /// A put that returns without reading what it was given nor completing it, as a store of a third party may that finds the
    /// object there already: the writer, past what the pipe holds, hears that the put stopped reading rather than waiting on
    /// a pipe nobody empties.
    /// </summary>
    [Fact]
    public async Task AWriteHearsOfAPutThatReturnedWithoutCompletingItsContent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using ObjectSegmentSink sink = new ObjectSegmentSink(new ReturnsAtOnce(inner), "data/returned.vortex", streamedFrom: 1 << 10);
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
        Assert.IsType<ObjectStoreException>(thrown);
        Assert.Contains("stopped reading", thrown.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// One write far larger than the pipe holds goes to the store a chunk at a time, the writer waiting while the pipe is
    /// full, so that the object counts a few mebibytes under its budget rather than the write's whole length, which the budget
    /// would count past its ceiling rather than refuse.
    /// </summary>
    [Fact]
    public async Task OneLargeWriteStreamsWithinWhatThePipeHolds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        QueryMemoryBudget budget = Budgets.Of(8 << 20, QueryMemoryBudget.Process);
        using Work work = budget.Engine.Begin(budget.Ceiling);
        using WriterMemory memory = new WriterMemory(work);
        await using PendingObject pending = new PendingObject(store, "data/large.vortex", memory, streamedFrom: 1 << 10, bound: -1);
        byte[] data = new byte[32 << 20];
        new Random(5).NextBytes(data);
        await pending.WriteAsync(data, ct);
        Assert.Equal(PutOutcome.Created, await pending.CommitAsync(ct));

        // The pipe holds 4 MiB before the writer waits, and a chunk more at most: the write's 32 never at once.
        Assert.True(budget.PeakBytes <= 6 << 20, $"{budget.PeakBytes >> 20} MiB counted at the peak of a write of 32 MiB.");

        byte[] stored = new byte[data.Length];
        ObjectRead read = await store.ReadAsync("data/large.vortex", 0, stored, null, ct);
        Assert.Equal(data.Length, read.BytesRead);
        Assert.True(stored.AsSpan().SequenceEqual(data));
    }

    /// <summary>
    /// The copy a streamed object keeps of the file's tail spares a read of the object once put, and is given up past 16 MiB:
    /// a budget that refuses it gives it up as well, and the object is written all the same, its tail read back once put.
    /// </summary>
    [Fact]
    public async Task ATailCopyTheBudgetRefusesIsGivenUpAndTheObjectWritten()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        QueryMemoryBudget budget = Budgets.Of(8 << 20, QueryMemoryBudget.Process);
        using Work work = budget.Engine.Begin(budget.Ceiling);
        using WriterMemory memory = new WriterMemory(work);
        await using PendingObject pending = new PendingObject(store, "data/tail.vortex", memory, streamedFrom: 1 << 10, bound: -1);
        await pending.WriteAsync(new byte[2 << 10], ct);
        Assert.True(pending.IsStreamed);

        // A tail of 12 MiB: under the 16 a copy may hold, past the 8 the budget grants.
        pending.KeepTail();
        byte[] tail = new byte[12 << 20];
        new Random(9).NextBytes(tail);
        await pending.WriteAsync(tail, ct);
        Assert.Null(pending.Tail());
        Assert.Equal(PutOutcome.Created, await pending.CommitAsync(ct));

        byte[] stored = new byte[tail.Length];
        ObjectRead read = await store.ReadAsync("data/tail.vortex", 2 << 10, stored, null, ct);
        Assert.Equal(tail.Length, read.BytesRead);
        Assert.True(stored.AsSpan().SequenceEqual(tail));
    }

    /// <summary>
    /// A commit cancelled while the store still sends the end of a streamed object: the put hears the cancellation, as the
    /// put of a held object does, rather than the commit waiting for the send to end.
    /// </summary>
    [Fact]
    public async Task ACommitCancelledWhileTheStoreSendsTheEndStopsThePut()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        SendsUntilCancelled store = new SendsUntilCancelled(inner);
        using WriterMemory memory = WriterMemory.OfProcess();
        await using PendingObject pending = new PendingObject(store, "data/slow.vortex", memory, streamedFrom: 1 << 10, bound: -1);
        await pending.WriteAsync(new byte[64 << 10], ct);

        using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<PutOutcome> commit = pending.CommitAsync(cancel.Token).AsTask();
        await store.ReadToTheEnd.Task.WaitAsync(ct);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commit.WaitAsync(Eventually.Patience, ct));
        Assert.Null(await inner.HeadAsync("data/slow.vortex", ct));
    }

    /// <summary>A store whose streamed put reads its content to the end, then sends until it is cancelled.</summary>
    private sealed class SendsUntilCancelled(IObjectStore inner) : ForwardingStore(inner)
    {
        internal TaskCompletionSource ReadToTheEnd { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<PutOutcome> PutAsync(string key, PipeReader content, long length, PutCondition condition, CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    ReadResult read = await content.ReadAsync(CancellationToken.None);
                    content.AdvanceTo(read.Buffer.End);
                    if (read.IsCompleted)
                    {
                        break;
                    }
                }
            }
            finally
            {
                await content.CompleteAsync();
            }

            ReadToTheEnd.TrySetResult();
            await new TaskCompletionSource().Task.WaitAsync(cancellationToken);
            return PutOutcome.Created;
        }
    }

    /// <summary>A store whose streamed put returns at once, the object there already, its content neither read nor completed.</summary>
    private sealed class ReturnsAtOnce(IObjectStore inner) : ForwardingStore(inner)
    {
        public override ValueTask<PutOutcome> PutAsync(string key, PipeReader content, long length, PutCondition condition, CancellationToken cancellationToken) =>
            ValueTask.FromResult(PutOutcome.Exists);
    }

    /// <summary>A store whose streamed put fails at once, its content neither read nor completed.</summary>
    private sealed class LeavesItsContent(IObjectStore inner) : ForwardingStore(inner)
    {
        public override ValueTask<PutOutcome> PutAsync(string key, PipeReader content, long length, PutCondition condition, CancellationToken cancellationToken) =>
            ValueTask.FromException<PutOutcome>(new ObjectStoreException($"This store refuses '{key}', and leaves its content as it is."));
    }
}
