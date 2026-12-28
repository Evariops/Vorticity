// The batches a store deletes a list of keys by.
//
// WHAT IS HELD: every key is in one batch, in the list's order, of a request's most; several batches are on their way at once
// and never more than eight; and the first that fails calls the others off, its failure thrown once none is on its way.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.ObjectStorage;
using Xunit;

namespace Vorticity.Tests.ObjectStorage;

public sealed class DeleteBatchesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(100, 1)]
    [InlineData(101, 2)]
    [InlineData(2_050, 21)]
    public async Task EveryKeyGoesInABatchAndEightAtOnce(int count, int batches)
    {
        string[] keys = [.. Enumerable.Range(0, count).Select(i => $"data/{i:D5}")];
        List<string[]> sent = [];
        int inFlight = 0;
        int most = 0;

        // The first batches wait for as many to be on their way as there may be.
        TaskCompletionSource full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await DeleteBatches.SendAsync(
            keys,
            100,
            async (batch, token) =>
            {
                lock (sent)
                {
                    sent.Add(batch);
                    most = Math.Max(most, ++inFlight);
                    if (inFlight == Math.Min(batches, DeleteBatches.AtOnce))
                    {
                        full.TrySetResult();
                    }
                }

                await full.Task.WaitAsync(token);
                await Task.Yield();
                lock (sent)
                {
                    inFlight--;
                }
            },
            Ct);
        Assert.Equal(batches, sent.Count);
        Assert.Equal(keys, sent.SelectMany(batch => batch));
        Assert.All(sent, batch => Assert.InRange(batch.Length, 1, 100));
        Assert.Equal(Math.Min(batches, DeleteBatches.AtOnce), most);
        Assert.Equal(0, inFlight);
    }

    [Fact]
    public async Task ABatchThatFailsCallsTheOthersOff()
    {
        string[] keys = [.. Enumerable.Range(0, 3_000).Select(i => $"data/{i:D5}")];
        int begun = 0;
        int calledOff = 0;
        int ended = 0;
        TaskCompletionSource never = new TaskCompletionSource();
        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await DeleteBatches.SendAsync(
            keys,
            100,
            async (batch, token) =>
            {
                int number = Interlocked.Increment(ref begun);
                try
                {
                    if (number == 2)
                    {
                        await Task.Yield();
                        throw new InvalidOperationException("The second batch is refused.");
                    }

                    if (number > 2)
                    {
                        await never.Task.WaitAsync(token);
                    }
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref calledOff);
                    throw;
                }
                finally
                {
                    Interlocked.Increment(ref ended);
                }
            },
            Ct));
        Assert.Contains("second", thrown.Message, StringComparison.Ordinal);
        Assert.InRange(begun, 2, 10);
        Assert.Equal(begun, ended);
        Assert.Equal(begun - 2, calledOff);
    }
}
