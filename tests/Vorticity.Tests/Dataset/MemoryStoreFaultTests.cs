// The injections of the in-memory store, failures and crashes, and what each one is for; and the
// latency a test wraps around it (SlowStore), since the store itself answers at once.
//
// The dataset's lookup invariant is stated in dependent requests: a cold clustering-key lookup
// completes within D round trips, D the requests it makes one after another, which no total of
// requests can prove, since parallel requests hide in a total. The first test here is the smallest
// instance of what the tests of that invariant count: requests issued together are one step, and
// requests issued in a row one step each. Its requests are held in rounds, which a busy machine
// cannot move, where a latency made the count a race.
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class MemoryStoreFaultTests
{
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public async Task RequestsIssuedTogetherAreOneStepAndRequestsInARowOneEach()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await inner.PutIfAbsentAsync("data/one", Bytes("0123456789"), ct);
        await using RoundStore rounds = new RoundStore(inner);
        await using CountingObjectStore store = new CountingObjectStore(rounds);

        // Eight requests sent before any answer: one round, in flight together while it is held, and one step.
        int read = await rounds.RoundsAsync(
            async () =>
            {
                Task<ObjectRange>[] reads = new Task<ObjectRange>[8];
                for (int i = 0; i < reads.Length; i++)
                {
                    reads[i] = store.GetRangeAsync("data/one", i, 1, ct).AsTask();
                }

                foreach (Task<ObjectRange> range in reads)
                {
                    (await range).Dispose();
                }

                return reads.Length;
            },
            [8],
            ct);
        Assert.Equal(read, store.CountOf(ObjectOperation.Read));
        Assert.Equal(1, store.DependentSteps);

        // Four requests, each sent once the one before answered: four rounds of one, and four steps.
        store.Reset();
        await rounds.RoundsAsync(
            async () =>
            {
                for (int i = 0; i < 4; i++)
                {
                    using ObjectRange range = await store.GetRangeAsync("data/one", i, 1, ct);
                }

                return 4;
            },
            [1, 1, 1, 1],
            ct);
        Assert.Equal(4, store.DependentSteps);
    }

    [Fact]
    public async Task AFailureThrowsAndChangesNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        await store.PutIfAbsentAsync("data/kept", Bytes("kept"), ct);

        store.Fails = (operation, key) => operation == ObjectOperation.Put && key == "data/new";
        await Assert.ThrowsAsync<ObjectStoreException>(
            async () => await store.PutIfAbsentAsync("data/new", Bytes("never"), ct));
        Assert.Null(await store.HeadAsync("data/new", ct));
        Assert.Equal(1, store.Count);

        store.Fails = null;
        Assert.Equal(PutOutcome.Created, await store.PutIfAbsentAsync("data/new", Bytes("now"), ct));
    }

    [Fact]
    public async Task ACrashLeavesTheObjectAndNeverTellsItsWriter()
    {
        // The state the rebase exists for: the put succeeded, the writer saw an exception, and
        // the key is now taken by bytes it wrote itself. A test that cannot produce this state
        // tests the easy half of the commit protocol.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        store.CrashesAfterPut = key => key == "commit/00000000000000000009.vxc";

        await Assert.ThrowsAsync<ObjectStoreException>(
            async () => await store.PutIfAbsentAsync("commit/00000000000000000009.vxc", Bytes("mine"), ct));

        ObjectHead head = Assert.NotNull(await store.HeadAsync("commit/00000000000000000009.vxc", ct));
        Assert.Equal(4, head.Length);

        // And the retry finds the key taken, which is exactly what a rebase has to recognise.
        store.CrashesAfterPut = null;
        Assert.Equal(
            PutOutcome.Exists,
            await store.PutIfAbsentAsync("commit/00000000000000000009.vxc", Bytes("mine"), ct));
    }

    [Fact]
    public async Task AFailedListDoesNotHideTheKeys()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        await store.PutIfAbsentAsync("data/a", Bytes("a"), ct);
        int calls = 0;
        store.Fails = (operation, _) => operation == ObjectOperation.List && calls++ == 0;

        await Assert.ThrowsAsync<ObjectStoreException>(
            async () => await store.ListAsync("data/", null, 10, ct));
        Assert.Equal(["data/a"], await store.ListAsync("data/", null, 10, ct));
    }

    [Fact]
    public async Task CancellationIsHonouredWhileWaitingOutTheLatency()
    {
        // The latency the tests that time round trips wrap around the store: a put cancelled while it waits never reaches it.
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using SlowStore slow = store.WithLatency(TimeSpan.FromSeconds(30));
        using CancellationTokenSource cancellation = new CancellationTokenSource();
        Task put = slow.PutIfAbsentAsync("data/slow", Bytes("x"), cancellation.Token).AsTask();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await put);
        Assert.Null(await store.HeadAsync("data/slow", TestContext.Current.CancellationToken));
    }
}
