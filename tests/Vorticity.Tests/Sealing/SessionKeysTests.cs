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

    private static DataKey NewKey() => new DataKey("key", new byte[32], new byte[] { 1, 2, 3 });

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
