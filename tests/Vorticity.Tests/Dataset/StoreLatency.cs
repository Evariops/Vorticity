// A store that answers late: what a test or a bench that measures round trips by the clock puts around the in-memory store,
// which answers at once.
using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.IO;

namespace Vorticity.Tests.Dataset;

/// <summary>A store's operations answered late.</summary>
internal static class StoreLatency
{
    /// <summary>The same store, each operation answered <paramref name="latency"/> after it is asked, a listing once.</summary>
    internal static SlowStore WithLatency(this IObjectStore store, TimeSpan latency) => new SlowStore(store) { Latency = latency };
}

/// <summary>
/// A store whose every operation waits <see cref="Latency"/> before the store under it does it: operations asked together
/// overlap, and the clock measures the depth of the chain of dependent ones rather than their count. A listing waits once,
/// for its first key. A test that asserts how many round trips a work takes holds them in rounds instead (<c>RoundStore</c>).
/// Linked into the benchmarks as well, with its base.
/// </summary>
/// <param name="inner">The store that does the work; this one never disposes it.</param>
internal sealed class SlowStore(IObjectStore inner) : ForwardingStore(inner)
{
    /// <summary>What every operation waits before it is forwarded; zero for none.</summary>
    internal TimeSpan Latency { get; set; }

    public override async ValueTask<ObjectRead> ReadAsync(string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken)
    {
        await WaitAsync(cancellationToken);
        return await Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken);
    }

    public override async ValueTask<ObjectRead> ReadTailAsync(string key, Memory<byte> destination, CancellationToken cancellationToken)
    {
        await WaitAsync(cancellationToken);
        return await Inner.ReadTailAsync(key, destination, cancellationToken);
    }

    public override async ValueTask<ObjectHead?> HeadAsync(string key, CancellationToken cancellationToken)
    {
        await WaitAsync(cancellationToken);
        return await Inner.HeadAsync(key, cancellationToken);
    }

    public override async ValueTask<PutOutcome> PutAsync(string key, PipeReader content, long length, PutCondition condition, CancellationToken cancellationToken)
    {
        // The wait ends only by its cancellation: a put cancelled before it reaches the store completes its content, as a
        // store that refuses a put does.
        Task waited = WaitAsync(cancellationToken);
        await waited.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        if (!waited.IsCompletedSuccessfully)
        {
            OperationCanceledException cancelled = new OperationCanceledException(cancellationToken);
            await content.CompleteAsync(cancelled);
            throw cancelled;
        }

        return await Inner.PutAsync(key, content, length, condition, cancellationToken);
    }

    public override async ValueTask DeleteAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        await WaitAsync(cancellationToken);
        await Inner.DeleteAsync(keys, cancellationToken);
    }

    public override async IAsyncEnumerable<ObjectListing> ListAsync(string prefix, string? startAfter, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await WaitAsync(cancellationToken);
        await foreach (ObjectListing listing in Inner.ListAsync(prefix, startAfter, cancellationToken))
        {
            yield return listing;
        }
    }

    private Task WaitAsync(CancellationToken cancellationToken) =>
        Latency > TimeSpan.Zero ? Task.Delay(Latency, cancellationToken) : Task.CompletedTask;
}
