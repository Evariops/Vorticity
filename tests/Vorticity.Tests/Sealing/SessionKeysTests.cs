// The keys a session holds: one still on its way when the session closes is wiped as it arrives, by the flow that asked for it.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Sealing;
using Xunit;

namespace Vorticity.Tests.Sealing;

public sealed class SessionKeysTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A key the keyring hands back after the session was disposed is wiped as it arrives, and its waiter told the session is gone.</summary>
    [Fact]
    public async Task AKeyArrivedAfterTheSessionClosedIsWiped()
    {
        HeldBackKeyring keyring = new HeldBackKeyring();
        SessionKeys keys = new SessionKeys(keyring);
        ValueTask<DataKey> waiting = keys.UnwrapAsync("key", Wrapped, ReadOnlyMemory<byte>.Empty, Ct);

        keys.Dispose();
        DataKey arrived = NewKey();
        keyring.Answer.SetResult(arrived);

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await waiting);
        Assert.Throws<ObjectDisposedException>(() => arrived.Retain());
    }

    /// <summary>A key whose only waiter gave up arrives into the cache, and the session wipes it as it closes.</summary>
    [Fact]
    public async Task AKeyNobodyWaitsForAnyMoreIsWipedWhenTheSessionCloses()
    {
        HeldBackKeyring keyring = new HeldBackKeyring();
        SessionKeys keys = new SessionKeys(keyring);
        using CancellationTokenSource gaveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        ValueTask<DataKey> waiting = keys.UnwrapAsync("key", Wrapped, ReadOnlyMemory<byte>.Empty, gaveUp.Token);
        await gaveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);

        DataKey arrived = NewKey();
        keyring.Answer.SetResult(arrived);
        using (DataKey lent = await keys.UnwrapAsync("key", Wrapped, ReadOnlyMemory<byte>.Empty, Ct))
        {
            Assert.Same(arrived, lent);
        }

        keys.Dispose();
        Assert.Throws<ObjectDisposedException>(() => arrived.Retain());
        Assert.Equal(1, keys.Unwraps);
    }

    /// <summary>
    /// A key whose only waiter gave up arrives into the cache, and goes past the bound on the keys as any key lent does,
    /// the oldest first: kept until the session closed, it held its place for good, and the next oldest went in its stead.
    /// </summary>
    [Fact]
    public async Task AKeyNobodyWaitsForAnyMoreGoesPastTheBound()
    {
        FirstHeldBackKeyring keyring = new FirstHeldBackKeyring();
        using SessionKeys keys = new SessionKeys(keyring);
        using CancellationTokenSource gaveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        ValueTask<DataKey> waiting = keys.UnwrapAsync("abandoned", Wrapped, ReadOnlyMemory<byte>.Empty, gaveUp.Token);
        await gaveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
        DataKey arrived = NewKey();
        keyring.First.SetResult(arrived);

        for (int i = 0; i < SessionKeys.MaxKeys; i++)
        {
            using DataKey lent = await keys.UnwrapAsync($"key {i}", Wrapped, ReadOnlyMemory<byte>.Empty, Ct);
        }

        Assert.Throws<ObjectDisposedException>(() => arrived.Retain());
        Assert.Equal(SessionKeys.MaxKeys + 1, keys.Unwraps);
    }

    /// <summary>A keyring that fails fails its waiter with its own failure, and the next open asks it again.</summary>
    [Fact]
    public async Task AKeyringThatFailsIsAskedAgainByTheNextOpen()
    {
        HeldBackKeyring keyring = new HeldBackKeyring();
        using SessionKeys keys = new SessionKeys(keyring);
        ValueTask<DataKey> waiting = keys.UnwrapAsync("key", Wrapped, ReadOnlyMemory<byte>.Empty, Ct);
        keyring.Answer.SetException(new IOException("The key service is down."));

        IOException failed = await Assert.ThrowsAsync<IOException>(async () => await waiting);
        Assert.Equal("The key service is down.", failed.Message);

        keyring.Reset();
        ValueTask<DataKey> again = keys.UnwrapAsync("key", Wrapped, ReadOnlyMemory<byte>.Empty, Ct);
        keyring.Answer.SetResult(NewKey());
        using DataKey lent = await again;
        Assert.Equal(2, keys.Unwraps);
    }

    /// <summary>
    /// Keys the keyring refuses, and keys unwrapped again past their age, leave no name in the order the keys go in: it holds
    /// one for each key held, a key held since before them included.
    /// </summary>
    [Fact]
    public async Task KeysRefusedOrExpiredLeaveNothingBehind()
    {
        StepClock clock = new StepClock();
        RefusingKeyring keyring = new RefusingKeyring();
        using SessionKeys keys = new SessionKeys(keyring, clock);
        await AskAsync(keys, "held");
        for (int i = 0; i < 5_000; i++)
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await keys.UnwrapAsync($"refused {i}", Wrapped, ReadOnlyMemory<byte>.Empty, Ct));
        }

        Assert.Equal(1, keys.Ordered);
        for (int i = 0; i < 100; i++)
        {
            await AskAsync(keys, "renewed");
            clock.Advance(SessionKeys.MaxAge);
        }

        Assert.Equal(2, keys.Ordered);
        Assert.Equal(1 + 5_000 + 100, keys.Unwraps);
    }

    /// <summary>
    /// A key unwrapped again past its age, or after a refusal, counts from then: past the bound the keys go in the order they
    /// were last unwrapped in, and not the one just unwrapped in the place its name first had.
    /// </summary>
    [Fact]
    public async Task TheOldestKeyGoesFirstAndNotOneJustRenewed()
    {
        StepClock clock = new StepClock();
        RefusingKeyring keyring = new RefusingKeyring();
        using SessionKeys keys = new SessionKeys(keyring, clock);
        await AskAsync(keys, "renewed");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await keys.UnwrapAsync("refused once", Wrapped, ReadOnlyMemory<byte>.Empty, Ct));
        clock.Advance(SessionKeys.MaxAge / 2);
        await AskAsync(keys, "oldest");
        await AskAsync(keys, "next oldest");
        clock.Advance(SessionKeys.MaxAge / 2);
        await AskAsync(keys, "renewed");
        keyring.Refuses = false;
        await AskAsync(keys, "refused once");
        for (int i = 4; i <= SessionKeys.MaxKeys; i++)
        {
            await AskAsync(keys, $"key {i}");
        }

        // One key past the bound: the oldest went, and every other is served from the cache.
        Assert.Equal(SessionKeys.MaxKeys, keys.Ordered);
        int unwraps = keys.Unwraps;
        await AskAsync(keys, "renewed");
        await AskAsync(keys, "refused once");
        await AskAsync(keys, "next oldest");
        Assert.Equal(unwraps, keys.Unwraps);
        await AskAsync(keys, "oldest");
        Assert.Equal(unwraps + 1, keys.Unwraps);
    }

    /// <summary>The file key drawn after the session closed is wiped as it arrives, and a keyring that failed is asked again.</summary>
    [Fact]
    public async Task TheFileKeyArrivedAfterTheSessionClosedIsWiped()
    {
        HeldBackKeyring keyring = new HeldBackKeyring();
        SessionKeys keys = new SessionKeys(keyring);
        ValueTask<DataKey> failing = keys.FileKeyAsync(Ct);
        keyring.Answer.SetException(new IOException("The key service is down."));
        await Assert.ThrowsAsync<IOException>(async () => await failing);

        keyring.Reset();
        ValueTask<DataKey> waiting = keys.FileKeyAsync(Ct);
        keys.Dispose();
        DataKey arrived = NewKey();
        keyring.Answer.SetResult(arrived);

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await waiting);
        Assert.Throws<ObjectDisposedException>(() => arrived.Retain());
    }

    private static ReadOnlyMemory<byte> Wrapped => new byte[] { 1, 2, 3 };

    /// <summary>Is lent the key <paramref name="name"/>, and lets it go.</summary>
    private static async Task AskAsync(SessionKeys keys, string name)
    {
        using DataKey lent = await keys.UnwrapAsync(name, Wrapped, ReadOnlyMemory<byte>.Empty, Ct);
    }

    private static DataKey NewKey() => new DataKey("key", new byte[32], new byte[] { 1, 2, 3 });

    /// <summary>
    /// A keyring whose first answer the test gives when it chooses, its waiter resumed in line, and which answers every other
    /// at once with a key of its own.
    /// </summary>
    private sealed class FirstHeldBackKeyring : VortexKeyring
    {
        private int _asked;

        internal TaskCompletionSource<DataKey> First { get; } = new TaskCompletionSource<DataKey>();

        public override ValueTask<DataKey> GenerateAsync(ReadOnlyMemory<byte> context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override ValueTask<DataKey> UnwrapAsync(string keyId, ReadOnlyMemory<byte> wrappedKey, ReadOnlyMemory<byte> context, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _asked) == 1
                ? new ValueTask<DataKey>(First.Task)
                : new ValueTask<DataKey>(new DataKey(keyId, new byte[32], wrappedKey.ToArray()));
    }

    /// <summary>A keyring that answers at once with a key of its own, and refuses the names that start with "refused" while it <see cref="Refuses"/>.</summary>
    private sealed class RefusingKeyring : VortexKeyring
    {
        internal bool Refuses { get; set; } = true;

        public override ValueTask<DataKey> GenerateAsync(ReadOnlyMemory<byte> context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override ValueTask<DataKey> UnwrapAsync(string keyId, ReadOnlyMemory<byte> wrappedKey, ReadOnlyMemory<byte> context, CancellationToken cancellationToken) =>
            Refuses && keyId.StartsWith("refused", StringComparison.Ordinal)
                ? throw new UnauthorizedAccessException("The key is revoked.")
                : new ValueTask<DataKey>(new DataKey(keyId, new byte[32], wrappedKey.ToArray()));
    }

    /// <summary>A keyring whose answer the test gives when it chooses.</summary>
    private sealed class HeldBackKeyring : VortexKeyring
    {
        internal TaskCompletionSource<DataKey> Answer { get; private set; } = new TaskCompletionSource<DataKey>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Reset() => Answer = new TaskCompletionSource<DataKey>(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<DataKey> GenerateAsync(ReadOnlyMemory<byte> context, CancellationToken cancellationToken) => new ValueTask<DataKey>(Answer.Task);

        public override ValueTask<DataKey> UnwrapAsync(string keyId, ReadOnlyMemory<byte> wrappedKey, ReadOnlyMemory<byte> context, CancellationToken cancellationToken) =>
            new ValueTask<DataKey>(Answer.Task);
    }
}
